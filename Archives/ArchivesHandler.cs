using System.Security.Cryptography;
using System.Text.Json;
using AlteredBgaApi.Deckfmt;
using GameApi.Data;
using GameApi.Data.Entities;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GameApi.Archives;

/// <summary>
/// Altered Arena games (Altered-Re-Union/GameApi#5): the game server sends each finished game's
/// archive with its metadata, the lobby (MatchMaking) lists the games, and the game server loads an
/// archive to replay it. The archive goes to the archive store, the game and its seats to
/// <c>GamesV2</c> and <c>PlayerGamesV2</c>.
///
/// GameApi decides nothing about who may read a game: every route is service-to-service. The lobby
/// checks the player's token and its own rules (a player of the game, a tournament's owner, an admin),
/// then has the game server load the archive, so the file never passes through the lobby.
///
/// - <c>POST /api/archives</c> (game server, <c>ApiKeys:GameServer</c>): multipart, a <c>metadata</c>
///   JSON part (<see cref="ArchiveUploadMetadata"/>) and an <c>archive</c> file part, the
///   <c>&lt;game id&gt;.archive.jsonl.zst</c> as the server wrote it, at most
///   <c>Archives:MaxArchiveBytes</c> (200 KB). Stored byte for byte; the acknowledgment comes once both
///   the object and its rows are written. Sending the same archive again is acknowledged and changes
///   nothing; a different archive under a stored game id is refused (409).
/// - <c>GET /api/archives</c> (lobby, <c>ApiKeys:Lobby</c>): the stored games, newest first, those of
///   one account with <c>?account=</c>.
/// - <c>GET /api/archives/{gameId}</c> (game server, <c>ApiKeys:GameServer</c>): the archive as stored.
/// </summary>
public static class ArchivesHandler
{
    public const string ArchiveContentType = "application/zstd";
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    /// <summary>Room for the multipart framing and the metadata part beside the archive (4 seats' decklists included).</summary>
    public const long MetadataAllowanceBytes = 64 * 1024;

    private static readonly JsonSerializerOptions MetadataJson = new(JsonSerializerDefaults.Web);
    private static readonly KeyedAsyncLock UploadLocks = new();

    public static async Task<IResult> UploadAsync(
        HttpContext httpContext, GameApiDbContext db, IArchiveStore store, IOptions<ArchiveStorageOptions> options,
        TimeProvider time, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var log = loggerFactory.CreateLogger(typeof(ArchivesHandler));
        if (!store.IsConfigured)
        {
            return Results.Problem("Archive storage is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var maxArchiveBytes = options.Value.MaxArchiveBytes;
        var maxRequestBytes = maxArchiveBytes + MetadataAllowanceBytes;
        if (httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
        {
            bodySize.MaxRequestBodySize = maxRequestBytes;
        }

        if (httpContext.Request.ContentLength is { } requestBytes && requestBytes > maxRequestBytes)
        {
            return TooLarge(maxArchiveBytes, $"The request is {requestBytes} bytes, more than an archive and its metadata may be.");
        }

        if (!httpContext.Request.HasFormContentType)
        {
            return Results.BadRequest(new { error = "Send multipart/form-data with a 'metadata' JSON part and an 'archive' file part." });
        }

        IFormCollection form;
        try
        {
            form = await httpContext.Request.ReadFormAsync(cancellationToken);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            // A body sent without a Content-Length that runs past the limit.
            return TooLarge(maxArchiveBytes, "The request is larger than an archive and its metadata may be.");
        }
        catch (Exception e) when (e is InvalidDataException or BadHttpRequestException || (e is IOException && !cancellationToken.IsCancellationRequested))
        {
            return Results.BadRequest(new { error = "The multipart body could not be read: " + e.Message });
        }

        var metadataText = await MetadataTextOf(form, cancellationToken);
        if (string.IsNullOrWhiteSpace(metadataText))
        {
            return Results.BadRequest(new { error = "The 'metadata' part is required." });
        }

        ArchiveUploadMetadata? metadata;
        try
        {
            metadata = JsonSerializer.Deserialize<ArchiveUploadMetadata>(metadataText, MetadataJson);
        }
        catch (JsonException e)
        {
            return Results.BadRequest(new { error = "The 'metadata' part is not valid JSON: " + e.Message });
        }

        if (metadata is null)
        {
            return Results.BadRequest(new { error = "The 'metadata' part must be a JSON object." });
        }

        if (ArchiveMetadataValidation.Validate(metadata) is { } problem)
        {
            return Results.BadRequest(new { error = problem });
        }

        var file = form.Files.GetFile("archive");
        if (file is null || file.Length == 0)
        {
            return Results.BadRequest(new { error = "The 'archive' file part is required." });
        }

        if (file.Length > maxArchiveBytes)
        {
            return TooLarge(maxArchiveBytes, $"The archive is {file.Length} bytes.", file.Length);
        }

        var content = new byte[file.Length];
        await using (var stream = file.OpenReadStream())
        {
            await stream.ReadExactlyAsync(content, cancellationToken);
        }

        if (ArchiveMetadataValidation.ValidateArchive(content) is { } archiveError)
        {
            return Results.BadRequest(new { error = archiveError });
        }

        var gameId = metadata.Game!;
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        var objectKey = ArchiveMetadataValidation.ObjectKeyOf(gameId);

        // Serialize concurrent uploads for the same gameId: in-process via UploadLocks and across instances
        // via PostgreSQL pg_advisory_xact_lock + uncommitted DB insert before S3 PutAsync. That way a losing
        // 409 request can NEVER overwrite the winning archive in S3, and an S3 PutAsync failure rolls back
        // the DB transaction cleanly so no row ever points at a missing object.
        using var uploadGuard = await UploadLocks.AcquireAsync(gameId, cancellationToken);

        var result = metadata.Result!;
        var winner = result.Winner is { } w ? (short?)w.Team!.Value : null;
        GameV2 BuildGame() => new()
        {
            GameId = gameId,
            Mode = metadata.Mode!,
            Format = ArchiveMetadataValidation.Clean(metadata.Format),
            IsPrivate = metadata.Private ?? false,
            Status = result.Status!,
            Winner = winner,
            IsDraw = result.Draw is not null,
            EndReason = ArchiveMetadataValidation.Clean(result.Winner?.Reason ?? result.Draw?.Reason),
            Days = result.Days!.Value,
            DurationMs = result.Duration!.Value,
            CreatedAt = DateOf(metadata.CreatedAt),
            StartedAt = DateOf(metadata.StartedAt),
            EndedAt = DateOf(metadata.EndedAt)!.Value,
            Engine = metadata.Engine!,
            ArchiveFormat = metadata.ArchiveFormat!,
            ArchiveKey = objectKey,
            ArchiveSizeBytes = content.Length,
            ArchiveSha256 = sha256,
            ReceivedAt = time.GetUtcNow(),
            Players = metadata.Seats!.Select((s, i) => new PlayerGameV2
            {
                GameId = gameId,
                Seat = (short)i,
                Team = ArchiveMetadataValidation.TeamOf(i),
                ReunionUserId = ArchiveMetadataValidation.Clean(s!.Account),
                Name = ArchiveMetadataValidation.Clean(s.Name),
                Bot = ArchiveMetadataValidation.Clean(s.Bot),
                IsWinner = winner == ArchiveMetadataValidation.TeamOf(i),
                Deck = EncodeDeck(s.Deck, gameId, i, log),
            }).ToList(),
        };

        GameV2 game;
        if (db.Database.IsRelational())
        {
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            if (db.Database.IsNpgsql())
            {
                var lockKey = "gameapi:archive:" + gameId;
                await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
            }

            var existing = await db.GamesV2.AsNoTracking().FirstOrDefaultAsync(g => g.GameId == gameId, cancellationToken);
            if (existing is not null)
            {
                return Resent(existing, sha256, log);
            }

            game = BuildGame();
            db.GamesV2.Add(game);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                await tx.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
                var stored = await db.GamesV2.AsNoTracking().FirstOrDefaultAsync(g => g.GameId == gameId, cancellationToken);
                if (stored is null)
                {
                    throw;
                }

                return Resent(stored, sha256, log);
            }

            await store.PutAsync(objectKey, content, cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        else
        {
            var existing = await db.GamesV2.AsNoTracking().FirstOrDefaultAsync(g => g.GameId == gameId, cancellationToken);
            if (existing is not null)
            {
                return Resent(existing, sha256, log);
            }

            game = BuildGame();
            await store.PutAsync(objectKey, content, cancellationToken);
            db.GamesV2.Add(game);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                var stored = await db.GamesV2.AsNoTracking().FirstOrDefaultAsync(g => g.GameId == gameId, cancellationToken);
                if (stored is null)
                {
                    throw;
                }

                return Resent(stored, sha256, log);
            }
        }

        log.LogInformation("Stored game {GameId} ({SizeBytes} bytes)", gameId, game.ArchiveSizeBytes);
        return Results.Created($"/api/archives/{gameId}", AckOf(game, duplicate: false));
    }

    public static async Task<IResult> ListAsync(
        GameApiDbContext db, IArchiveStore store, [AsParameters] ArchivesQuery query, CancellationToken cancellationToken)
    {
        if (!store.IsConfigured)
        {
            return Results.Problem("Archive storage is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var page = query.Page < 1 ? 1 : query.Page;
        var pageSize = query.PageSize is < 1 or > MaxPageSize ? DefaultPageSize : query.PageSize;

        var games = db.GamesV2.AsQueryable();
        if (!string.IsNullOrEmpty(query.Account))
        {
            games = games.Where(g => g.Players.Any(p => p.ReunionUserId == query.Account));
        }

        var totalCount = await games.CountAsync(cancellationToken);
        var offset = (long)(page - 1) * pageSize;
        List<GameV2> rows = offset >= totalCount || offset > int.MaxValue
            ? []
            : await games
                .Include(g => g.Players)
                .OrderByDescending(g => g.EndedAt)
                .ThenBy(g => g.GameId)
                .Skip((int)offset)
                .Take(pageSize)
                .AsNoTracking()
                .ToListAsync(cancellationToken);

        return Results.Ok(new ArchiveListResponse(rows.Select(SummaryOf).ToList(), totalCount, page, pageSize));
    }

    public static async Task<IResult> DownloadAsync(
        GameApiDbContext db, IArchiveStore store, string gameId, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        if (!store.IsConfigured)
        {
            return Results.Problem("Archive storage is not configured.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var game = ArchiveMetadataValidation.IsValidGameId(gameId)
            ? await db.GamesV2.AsNoTracking().FirstOrDefaultAsync(g => g.GameId == gameId, cancellationToken)
            : null;
        if (game is null)
        {
            return Results.NotFound(new { error = "No such game." });
        }

        var stream = await store.OpenReadAsync(game.ArchiveKey, cancellationToken);
        if (stream is null)
        {
            loggerFactory.CreateLogger(typeof(ArchivesHandler))
                .LogError("Game {GameId} has a row but no object {ObjectKey} in the archive store", gameId, game.ArchiveKey);
            return Results.Problem("The archive is missing from storage.", statusCode: StatusCodes.Status500InternalServerError);
        }

        return Results.Stream(stream, ArchiveContentType, game.ArchiveKey);
    }

    /// <summary>413, with the limit spelled out for the game server's log.</summary>
    private static IResult TooLarge(long maxArchiveBytes, string what, long? archiveBytes = null) =>
        Results.Json(
            new
            {
                error = $"{what} An archive may be at most {maxArchiveBytes} bytes ({maxArchiveBytes / 1024} KB) compressed.",
                maxArchiveBytes,
                archiveBytes,
            },
            statusCode: StatusCodes.Status413PayloadTooLarge);

    /// <summary>A game id already stored: the same archive again is a resend; another one is a different game under the same id.</summary>
    private static IResult Resent(GameV2 stored, string sha256, ILogger log)
    {
        if (stored.ArchiveSha256 != sha256)
        {
            log.LogError("Game {GameId} was sent with a different archive ({Sha256}) than the one stored ({StoredSha256}); refused",
                stored.GameId, sha256, stored.ArchiveSha256);
            return Results.Conflict(new
            {
                error = $"Game {stored.GameId} is already stored with a different archive: two games share this id.",
                storedSha256 = stored.ArchiveSha256,
            });
        }

        return Results.Ok(AckOf(stored, duplicate: true));
    }

    /// <summary>The decklist as Deckfmt, like PlayerGames.Deck. Null when none was sent, or when it cannot be encoded (a card the tables don't know): the game is stored anyway.</summary>
    private static string? EncodeDeck(string? list, string gameId, int seat, ILogger log)
    {
        if (string.IsNullOrWhiteSpace(list))
        {
            return null;
        }

        try
        {
            return DeckfmtCodec.EncodeList(list.Replace("\r", ""));
        }
        catch (Exception e)
        {
            log.LogWarning(e, "The deck of seat {Seat} of game {GameId} could not be encoded; stored without it", seat, gameId);
            return null;
        }
    }

    private static ArchiveAck AckOf(GameV2 g, bool duplicate) =>
        new(g.GameId, g.ArchiveKey, g.ArchiveSizeBytes, g.ArchiveSha256, g.ReceivedAt, duplicate);

    private static ArchiveSummary SummaryOf(GameV2 g) => new(
        g.GameId, g.Mode, g.Format, g.IsPrivate, g.Status, g.Winner, g.IsDraw, g.EndReason, g.Days, g.DurationMs,
        g.CreatedAt, g.StartedAt, g.EndedAt, g.ReceivedAt, g.Engine,
        g.Players.OrderBy(p => p.Seat)
            .Select(p => new ArchiveSeatSummary(p.Seat, p.Team, p.Name, p.Bot, p.ReunionUserId, p.IsWinner, p.Deck))
            .ToList(),
        g.ArchiveSizeBytes);

    private static async Task<string?> MetadataTextOf(IFormCollection form, CancellationToken cancellationToken)
    {
        // A plain field, or a part with a file name (curl -F metadata=@meta.json): both are accepted.
        if (form.TryGetValue("metadata", out var field) && !string.IsNullOrEmpty(field.ToString()))
        {
            return field.ToString();
        }

        if (form.Files.GetFile("metadata") is { } file)
        {
            using var reader = new StreamReader(file.OpenReadStream());
            return await reader.ReadToEndAsync(cancellationToken);
        }

        return null;
    }

    private static DateTimeOffset? DateOf(long? unixMilliseconds) =>
        unixMilliseconds is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    /// <summary>Ref-counted per-key async mutex that evicts and disposes entries once no waiter or holder remains.</summary>
    private sealed class KeyedAsyncLock
    {
        private sealed class Entry
        {
            public readonly SemaphoreSlim Gate = new(1, 1);
            public int RefCount;
        }

        private readonly object _sync = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

        public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
        {
            Entry entry;
            lock (_sync)
            {
                if (!_entries.TryGetValue(key, out entry!))
                {
                    entry = new Entry();
                    _entries[key] = entry;
                }
                entry.RefCount++;
            }

            try
            {
                await entry.Gate.WaitAsync(ct);
            }
            catch
            {
                ReleaseEntry(key, entry, releaseGate: false);
                throw;
            }

            return new Releaser(this, key, entry);
        }

        private void ReleaseEntry(string key, Entry entry, bool releaseGate)
        {
            if (releaseGate)
            {
                entry.Gate.Release();
            }

            var shouldDispose = false;
            lock (_sync)
            {
                entry.RefCount--;
                if (entry.RefCount == 0)
                {
                    _entries.Remove(key);
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
            {
                entry.Gate.Dispose();
            }
        }

        private sealed class Releaser(KeyedAsyncLock owner, string key, Entry entry) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    owner.ReleaseEntry(key, entry, releaseGate: true);
                }
            }
        }
    }
}

public sealed record ArchivesQuery(int Page = 1, int PageSize = ArchivesHandler.DefaultPageSize, string? Account = null);

/// <summary>The acknowledgment the game server waits for before it deletes a game's journal.</summary>
public sealed record ArchiveAck(string Game, string ObjectKey, long SizeBytes, string Sha256, DateTimeOffset ReceivedAt, bool Duplicate);

public sealed record ArchiveListResponse(IReadOnlyList<ArchiveSummary> Games, int TotalCount, int Page, int PageSize);

public sealed record ArchiveSummary(
    string Game,
    string Mode,
    string? Format,
    bool Private,
    string Status,
    short? Winner,
    bool Draw,
    string? EndReason,
    int Days,
    long DurationMs,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset EndedAt,
    DateTimeOffset ReceivedAt,
    string Engine,
    IReadOnlyList<ArchiveSeatSummary> Seats,
    long SizeBytes);

/// <summary>A seat as the list shows it, account included: the lobby is trusted, and chooses what it hands on. <c>Deck</c> is Deckfmt.</summary>
public sealed record ArchiveSeatSummary(int Seat, int Team, string? Name, string? Bot, string? Account, bool Winner, string? Deck);
