using System.Text.RegularExpressions;

namespace GameApi.Archives;

/// <summary>
/// The <c>metadata</c> part of <c>POST /api/archives</c>: what the game server knows of a game, sent
/// beside its archive (game-archive-format.md, section 8). Dates are Unix time in milliseconds, UTC, as
/// the archive writes them. Unknown keys are ignored, so <c>result</c> can be the archive's end line as
/// it is (<c>steps</c>, <c>winner.winners</c>... are not kept).
/// </summary>
public sealed record ArchiveUploadMetadata(
    string? Game,
    string? ArchiveFormat,
    string? Engine,
    string? Mode,
    string? Format,
    bool? Private,
    long? CreatedAt,
    long? StartedAt,
    long? EndedAt,
    List<ArchiveSeatMetadata?>? Seats,
    ArchiveResultMetadata? Result);

/// <summary>
/// One seat, in seat order. <c>account</c>: the player's ReUnion account (the token's <c>sub</c>);
/// <c>bot</c>: the AI that played it; <c>deck</c>: the decklist as submitted, one
/// <c>&lt;quantity&gt; &lt;card reference&gt;</c> per line.
/// </summary>
public sealed record ArchiveSeatMetadata(string? Name, string? Account, string? Bot, string? Deck);

/// <summary>The archive's end line: <c>status</c>, <c>winner</c> or <c>draw</c>, <c>days</c>, <c>duration</c>.</summary>
public sealed record ArchiveResultMetadata(
    string? Status,
    ArchiveWinnerMetadata? Winner,
    ArchiveDrawMetadata? Draw,
    int? Days,
    long? Duration);

public sealed record ArchiveWinnerMetadata(int? Team, string? Reason);

public sealed record ArchiveDrawMetadata(string? Reason);

public static partial class ArchiveMetadataValidation
{
    public const string OneVsOne = "oneVsOne";
    public const string TwoVsTwo = "twoVsTwo";
    public const string Finished = "finished";
    public const int MaxTextLength = 128;
    public const int MaxDeckLength = 16 * 1024;

    private static readonly string[] Statuses = [Finished, "abandoned", "voided"];

    // zstd frame magic number, little-endian 0xFD2FB528 (RFC 8878, section 3.1.1).
    private static readonly byte[] ZstdMagic = [0x28, 0xB5, 0x2F, 0xFD];

    // Largest Unix millisecond DateTimeOffset accepts (9999-12-31T23:59:59.999Z).
    private const long MaxUnixMilliseconds = 253_402_300_799_999;

    /// <summary>A game id is a file name: letters, digits, '-' and '_' only, so it can never escape the store's key space.</summary>
    public static bool IsValidGameId(string? gameId) => gameId is not null && GameIdPattern().IsMatch(gameId);

    public static string ObjectKeyOf(string gameId) => gameId + ".archive.jsonl.zst";

    public static bool LooksLikeZstd(ReadOnlySpan<byte> content) => content.StartsWith(ZstdMagic);

    /// <summary>How many seats a mode has: 2 in 1v1, 4 in 2v2.</summary>
    public static int SeatsOf(string mode) => mode == TwoVsTwo ? 4 : 2;

    /// <summary>A seat's team, numbered as GameV2.Winner: the seat in 1v1, and teams {0, 2} = 0, {1, 3} = 1 in 2v2.</summary>
    public static short TeamOf(int seat) => (short)(seat % 2);

    /// <summary>The first problem with the metadata, or null when it can be stored.</summary>
    public static string? Validate(ArchiveUploadMetadata m)
    {
        if (!IsValidGameId(m.Game))
        {
            return "game is required: 1 to 64 letters, digits, '-' or '_'.";
        }

        if (TextProblem(m.ArchiveFormat, "archiveFormat", 16, required: true) is { } archiveFormat) return archiveFormat;
        if (TextProblem(m.Engine, "engine", 64, required: true) is { } engine) return engine;
        if (m.Mode is not (OneVsOne or TwoVsTwo))
        {
            return $"mode is required: '{OneVsOne}' or '{TwoVsTwo}'.";
        }

        if (TextProblem(m.Format, "format", 32) is { } format) return format;

        if (m.EndedAt is null)
        {
            return "endedAt is required.";
        }

        foreach (var (value, name) in new[] { (m.CreatedAt, "createdAt"), (m.StartedAt, "startedAt"), (m.EndedAt, "endedAt") })
        {
            if (value is < 0 or > MaxUnixMilliseconds)
            {
                return $"{name} must be Unix time in milliseconds.";
            }
        }

        var seats = SeatsOf(m.Mode);
        if (m.Seats is null || m.Seats.Count != seats)
        {
            return $"seats is required: {seats} entries in {m.Mode}, in seat order.";
        }

        for (var i = 0; i < m.Seats.Count; i++)
        {
            var seat = m.Seats[i];
            if (seat is null)
            {
                return $"seats[{i}] must be an object (an empty one for a seat with no name or account).";
            }

            if (TextProblem(seat.Name, $"seats[{i}].name", MaxTextLength) is { } name) return name;
            if (TextProblem(seat.Account, $"seats[{i}].account", MaxTextLength) is { } account) return account;
            if (TextProblem(seat.Bot, $"seats[{i}].bot", MaxTextLength) is { } bot) return bot;
            if (DeckProblem(seat.Deck, $"seats[{i}].deck") is { } deck) return deck;
        }

        return ResultProblem(m.Result);
    }

    /// <summary>Empty or blank text counts as absent.</summary>
    public static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static string? ResultProblem(ArchiveResultMetadata? result)
    {
        if (result is null)
        {
            return "result is required: the archive's end line (status, winner or draw, days, duration).";
        }

        if (result.Status is null || !Statuses.Contains(result.Status))
        {
            return $"result.status is required: {string.Join(", ", Statuses.Select(s => $"'{s}'"))}.";
        }

        if (result.Winner is not null && result.Draw is not null)
        {
            return "result has both a winner and a draw.";
        }

        if (result.Status == Finished && result.Winner is null && result.Draw is null)
        {
            return "result.winner or result.draw is required for a finished game.";
        }

        if (result.Status != Finished && (result.Winner is not null || result.Draw is not null))
        {
            return $"result.winner and result.draw are only for a finished game, not a(n) {result.Status} one.";
        }

        if (result.Winner is { } winner)
        {
            if (winner.Team is not (0 or 1))
            {
                return "result.winner.team is required: 0 or 1.";
            }

            if (TextProblem(winner.Reason, "result.winner.reason", 32) is { } reason) return reason;
        }

        if (result.Draw is { } draw && TextProblem(draw.Reason, "result.draw.reason", 32) is { } drawReason)
        {
            return drawReason;
        }

        if (result.Days is null or < 0)
        {
            return "result.days is required: the day the game ended on.";
        }

        if (result.Duration is null or < 0)
        {
            return "result.duration is required: the game time in milliseconds.";
        }

        return null;
    }

    private static string? TextProblem(string? value, string name, int maxLength, bool required = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return required ? $"{name} is required." : null;
        }

        if (value.Length > maxLength)
        {
            return $"{name} must be at most {maxLength} characters.";
        }

        return value.Any(char.IsControl) ? $"{name} must not hold control characters." : null;
    }

    private static string? DeckProblem(string? deck, string name)
    {
        if (deck is null)
        {
            return null;
        }

        if (deck.Length > MaxDeckLength)
        {
            return $"{name} must be at most {MaxDeckLength} characters.";
        }

        return deck.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
            ? $"{name} must not hold control characters other than line breaks."
            : null;
    }

    // \z, not $: $ also matches before a final newline.
    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex GameIdPattern();
}
