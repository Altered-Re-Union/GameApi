using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AlteredBgaApi.Deckfmt;
using GameApi.Archives;
using GameApi.Data;
using GameApi.Data.Entities;
using GameApi.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ZstdSharp;

namespace GameApi.Tests.Archives;

public sealed class ArchivesEndpointTests : IAsyncLifetime
{
    private const string Alice = "kc-alice";
    private const string Bob = "kc-bob";
    private const string Carol = "kc-carol";
    private const string Dan = "kc-dan";

    private const string AxDeck = "1 ALT_CORE_B_AX_01_C\n3 ALT_CORE_B_AX_04_C\n";
    private const string BrDeck = "1 ALT_CORE_B_BR_02_C\n3 ALT_CORE_B_BR_19_C\n";

    private const long MaxArchiveBytes = 200 * 1024;

    private readonly GameApiFactory _factory = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _factory.DisposeAsync().AsTask();

    // --- POST /api/archives: who may send -----------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("wrong-key")]
    public async Task Upload_ReturnsUnauthorized_WithoutTheGameServerKey(string? key)
    {
        var client = _factory.CreateClient();
        if (key is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        var response = await client.PostAsync("/api/archives", Upload(Metadata("g1"), Archive()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_factory.ArchiveStore.Objects);
    }

    [Fact]
    public async Task Upload_ReturnsUnauthorized_WithTheLobbyKey()
    {
        var response = await Lobby().PostAsync("/api/archives", Upload(Metadata("g1"), Archive()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // --- POST /api/archives: what is stored ---------------------------------

    [Fact]
    public async Task Upload_StoresTheArchiveAsSent_AndTheGameAndItsSeats_AndAcknowledges()
    {
        var archive = Archive(seed: 7);

        var response = await GameServer().PostAsync("/api/archives", Upload(Metadata("3f9a01c27be04d11"), archive));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("/api/archives/3f9a01c27be04d11", response.Headers.Location?.ToString());
        var ack = await response.Content.ReadFromJsonAsync<ArchiveAck>();
        Assert.NotNull(ack);
        Assert.Equal("3f9a01c27be04d11", ack.Game);
        Assert.Equal("3f9a01c27be04d11.archive.jsonl.zst", ack.ObjectKey);
        Assert.Equal(archive.Length, ack.SizeBytes);
        Assert.False(ack.Duplicate);

        Assert.Equal(archive, _factory.ArchiveStore.Objects["3f9a01c27be04d11.archive.jsonl.zst"]);

        var game = await StoredGame("3f9a01c27be04d11");
        Assert.Equal("oneVsOne", game.Mode);
        Assert.Equal("Frontier", game.Format);
        Assert.False(game.IsPrivate);
        Assert.Equal("finished", game.Status);
        Assert.Equal((short)0, game.Winner);
        Assert.False(game.IsDraw);
        Assert.Equal("checkVictory", game.EndReason);
        Assert.Equal(6, game.Days);
        Assert.Equal(912345, game.DurationMs);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1767225600000), game.CreatedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1767225642000), game.StartedAt);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1767226555000), game.EndedAt);
        Assert.Equal("0.7.0", game.Engine);
        Assert.Equal("1.0", game.ArchiveFormat);
        Assert.Equal("3f9a01c27be04d11.archive.jsonl.zst", game.ArchiveKey);
        Assert.Equal(archive.Length, game.ArchiveSizeBytes);
        Assert.Equal(ack.Sha256, game.ArchiveSha256);

        var seats = game.Players.OrderBy(p => p.Seat).ToList();
        Assert.Equal([0, 1], seats.Select(p => (int)p.Seat));
        Assert.Equal([0, 1], seats.Select(p => (int)p.Team));
        Assert.Equal([Alice, Bob], seats.Select(p => p.ReunionUserId));
        Assert.Equal(["Alice", "Bob"], seats.Select(p => p.Name));
        Assert.Equal([true, false], seats.Select(p => p.IsWinner));
        Assert.Equal(DeckfmtCodec.EncodeList(AxDeck), seats[0].Deck);
        Assert.Contains("ALT_CORE_B_BR_19_C", DeckfmtCodec.DecodeList(seats[1].Deck!));
    }

    [Fact]
    public async Task Upload_OfATwoVsTwoGame_GivesSeats0And2Team0_AndSeats1And3Team1()
    {
        var metadata = Metadata("g2v2", seats: [(Alice, "Alice"), (Bob, "Bob"), (Carol, "Carol"), (Dan, "Dan")]);
        metadata["mode"] = "twoVsTwo";
        metadata["result"] = JsonNode.Parse("""{"status":"finished","winner":{"team":1,"winners":[1,3],"reason":"concession"},"days":3,"duration":500000}""");

        var response = await GameServer().PostAsync("/api/archives", Upload(metadata, Archive()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var game = await StoredGame("g2v2");
        Assert.Equal((short)1, game.Winner);
        var seats = game.Players.OrderBy(p => p.Seat).ToList();
        Assert.Equal([0, 1, 0, 1], seats.Select(p => (int)p.Team));
        Assert.Equal([false, true, false, true], seats.Select(p => p.IsWinner));
    }

    [Fact]
    public async Task Upload_OfADraw_HasNoWinner()
    {
        var metadata = Metadata("gdraw");
        metadata["result"] = JsonNode.Parse("""{"status":"finished","draw":{"reason":"agreed"},"days":9,"duration":1000}""");

        await GameServer().PostAsync("/api/archives", Upload(metadata, Archive()));

        var game = await StoredGame("gdraw");
        Assert.Null(game.Winner);
        Assert.True(game.IsDraw);
        Assert.Equal("agreed", game.EndReason);
        Assert.All(game.Players, p => Assert.False(p.IsWinner));
    }

    [Fact]
    public async Task Upload_OfAnAbandonedGame_HasNoWinnerAndNoDraw()
    {
        var metadata = Metadata("gleft");
        metadata["result"] = JsonNode.Parse("""{"status":"abandoned","days":1,"duration":2000}""");

        await GameServer().PostAsync("/api/archives", Upload(metadata, Archive()));

        var game = await StoredGame("gleft");
        Assert.Equal("abandoned", game.Status);
        Assert.Null(game.Winner);
        Assert.False(game.IsDraw);
        Assert.Null(game.EndReason);
    }

    [Fact]
    public async Task Upload_KeepsTheGame_WhenADeckCannotBeEncoded_OrIsMissing()
    {
        var metadata = Metadata("gdeck");
        metadata["seats"]![0]!["deck"] = "1 ALT_NOSUCHSET_B_AX_01_C\n";
        metadata["seats"]![1]!.AsObject().Remove("deck");

        var response = await GameServer().PostAsync("/api/archives", Upload(metadata, Archive()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var game = await StoredGame("gdeck");
        Assert.All(game.Players, p => Assert.Null(p.Deck));
    }

    [Fact]
    public async Task Upload_StoresABotSeat_WithoutAnAccount()
    {
        var metadata = Metadata("gbot");
        metadata["seats"]![1] = new JsonObject { ["bot"] = "deck:zhen-zephyr", ["deck"] = BrDeck };

        await GameServer().PostAsync("/api/archives", Upload(metadata, Archive()));

        var bot = (await StoredGame("gbot")).Players.Single(p => p.Seat == 1);
        Assert.Null(bot.ReunionUserId);
        Assert.Null(bot.Name);
        Assert.Equal("deck:zhen-zephyr", bot.Bot);
    }

    [Fact]
    public async Task Upload_AcceptsTheMetadataAsAFilePart()
    {
        var content = new MultipartFormDataContent
        {
            { new ByteArrayContent(Encoding.UTF8.GetBytes(Metadata("g1").ToJsonString())), "metadata", "metadata.json" },
            { new ByteArrayContent(Archive()), "archive", "g1.archive.jsonl.zst" },
        };

        var response = await GameServer().PostAsync("/api/archives", content);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    // --- POST /api/archives: sent twice -------------------------------------

    [Fact]
    public async Task Upload_OfTheSameArchiveAgain_IsAcknowledgedAgain_AndChangesNothing()
    {
        var client = GameServer();
        var archive = Archive(seed: 1);
        await client.PostAsync("/api/archives", Upload(Metadata("g1"), archive));

        var again = await client.PostAsync("/api/archives", Upload(Metadata("g1"), archive));

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.True((await again.Content.ReadFromJsonAsync<ArchiveAck>())!.Duplicate);
        Assert.Equal(1, _factory.ArchiveStore.Puts);
    }

    [Fact]
    public async Task Upload_OfADifferentArchiveUnderAStoredGameId_IsAConflict_AndKeepsTheFirst()
    {
        var client = GameServer();
        var first = Archive(seed: 1);
        await client.PostAsync("/api/archives", Upload(Metadata("g1"), first));

        var other = await client.PostAsync("/api/archives", Upload(Metadata("g1"), Archive(seed: 2)));

        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
        Assert.Contains("two games share this id", (await other.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(first, _factory.ArchiveStore.Objects["g1.archive.jsonl.zst"]);
        Assert.Equal(1, _factory.ArchiveStore.Puts);
    }

    [Fact]
    public async Task Upload_ConcurrentDifferentPayloads_NeverCorruptsStoredArchiveOrSha256()
    {
        _factory.ArchiveStore.OnBeforePutAsync = async (_, ct) => await Task.Delay(15, ct);
        try
        {
            var client = GameServer();
            for (var round = 0; round < 5; round++)
            {
                var gameId = $"race-{round}";
                var payloadA = Archive(seed: round * 2 + 1, size: 20 * 1024);
                var payloadB = Archive(seed: round * 2 + 2, size: 20 * 1024);
                var putsBefore = _factory.ArchiveStore.Puts;

                var t1 = client.PostAsync("/api/archives", Upload(Metadata(gameId), payloadA));
                var t2 = client.PostAsync("/api/archives", Upload(Metadata(gameId), payloadB));
                var responses = await Task.WhenAll(t1, t2);

                var codes = responses.Select(r => r.StatusCode).OrderBy(c => c).ToArray();
                Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], codes);
                Assert.Equal(putsBefore + 1, _factory.ArchiveStore.Puts);

                var dbGame = await StoredGame(gameId);
                var downloaded = await (await client.GetAsync($"/api/archives/{gameId}")).Content.ReadAsByteArrayAsync();
                var downloadedSha = Convert.ToHexStringLower(SHA256.HashData(downloaded));
                Assert.Equal(dbGame.ArchiveSha256, downloadedSha);
                Assert.Equal(dbGame.ArchiveSizeBytes, downloaded.Length);
            }
        }
        finally
        {
            _factory.ArchiveStore.OnBeforePutAsync = null;
        }
    }

    [Fact]
    public async Task Upload_ConcurrentIdenticalPayloads_StoresOnceAndReturns201And200s()
    {
        var client = GameServer();
        var payload = Archive(seed: 42, size: 4096);
        var tasks = Enumerable.Range(0, 5)
            .Select(_ => client.PostAsync("/api/archives", Upload(Metadata("same-race"), payload)))
            .ToArray();
        var responses = await Task.WhenAll(tasks);

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, _factory.ArchiveStore.Puts);
    }

    [Fact]
    public async Task Upload_RejectsCorruptZstdFrame_DecompressionBomb_AndNonHeaderNdjson()
    {
        var client = GameServer();

        // 1. Corrupt zstd frame with valid 4-byte magic.
        byte[] corrupt = [0x28, 0xB5, 0x2F, 0xFD, 0xDE, 0xAD, 0xBE, 0xEF];
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/archives", Upload(Metadata("gcorrupt"), corrupt))).StatusCode);

        // 2. 50 MiB zero-byte decompression bomb (compresses to ~2 KB, well under 200 KB compressed limit).
        byte[] bomb;
        using (var compressor = new Compressor(3))
        {
            bomb = compressor.Wrap(new byte[50 * 1024 * 1024]).ToArray();
        }
        Assert.True(bomb.Length < MaxArchiveBytes);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/archives", Upload(Metadata("gbomb"), bomb))).StatusCode);

        // 3. Valid zstd stream whose first line is not a header JSON object.
        byte[] badNdjson;
        using (var compressor = new Compressor(3))
        {
            badNdjson = compressor.Wrap(Encoding.UTF8.GetBytes("{\"type\":\"step\"}\n")).ToArray();
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/archives", Upload(Metadata("gbadjson"), badNdjson))).StatusCode);

        Assert.Empty(_factory.ArchiveStore.Objects);
    }

    // --- POST /api/archives: the size limit ---------------------------------

    [Fact]
    public async Task Upload_AcceptsAnArchiveOfExactlyTheLimit()
    {
        var response = await GameServer().PostAsync("/api/archives", Upload(Metadata("g1"), Archive(size: (int)MaxArchiveBytes)));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Upload_RefusesAnArchiveOverTheLimit_With413_AndSaysWhatTheLimitIs()
    {
        var response = await GameServer().PostAsync("/api/archives", Upload(Metadata("g1"), Archive(size: (int)MaxArchiveBytes + 1)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            "The archive is 204801 bytes. An archive may be at most 204800 bytes (200 KB) compressed.",
            body.GetProperty("error").GetString());
        Assert.Equal(MaxArchiveBytes, body.GetProperty("maxArchiveBytes").GetInt64());
        Assert.Equal(MaxArchiveBytes + 1, body.GetProperty("archiveBytes").GetInt64());
        Assert.Empty(_factory.ArchiveStore.Objects);
        Assert.Null(await FindGame("g1"));
    }

    [Fact]
    public async Task Upload_RefusesARequestFarOverTheLimit_With413_BeforeReadingIt()
    {
        var response = await GameServer().PostAsync("/api/archives", Upload(Metadata("g1"), Archive(size: 1024 * 1024)));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.EndsWith("An archive may be at most 204800 bytes (200 KB) compressed.", body.GetProperty("error").GetString());
        Assert.Equal(MaxArchiveBytes, body.GetProperty("maxArchiveBytes").GetInt64());
        Assert.Empty(_factory.ArchiveStore.Objects);
    }

    // --- POST /api/archives: refused metadata -------------------------------

    public static TheoryData<string, string> BadMetadata => new()
    {
        { "game", "\"../escape\"" },
        { "game", "\"g1\\n\"" },
        { "game", "null" },
        { "archiveFormat", "null" },
        { "engine", "\"\"" },
        { "mode", "null" },
        { "mode", "\"freeForAll\"" },
        { "format", "\"Frontier\\u0007\"" },
        { "endedAt", "null" },
        { "createdAt", "-1" },
        { "seats", "[]" },
        { "seats", "[null, {}]" },
        { "seats", "[{}, {}, {}]" },
        { "seats", "[{\"deck\":\"1 ALT_CORE_B_AX_01_C\\u0000\"}, {}]" },
        { "result", "null" },
        { "result", "{\"steps\":3}" },
        { "result", "{\"status\":\"won\",\"winner\":{\"team\":0},\"days\":1,\"duration\":1}" },
        { "result", "{\"status\":\"finished\",\"days\":1,\"duration\":1}" },
        { "result", "{\"status\":\"finished\",\"winner\":{\"team\":2},\"days\":1,\"duration\":1}" },
        { "result", "{\"status\":\"finished\",\"winner\":{},\"days\":1,\"duration\":1}" },
        { "result", "{\"status\":\"finished\",\"winner\":{\"team\":0},\"draw\":{\"reason\":\"agreed\"},\"days\":1,\"duration\":1}" },
        { "result", "{\"status\":\"abandoned\",\"winner\":{\"team\":0},\"days\":1,\"duration\":1}" },
        { "result", "{\"status\":\"finished\",\"winner\":{\"team\":0},\"duration\":1}" },
        { "result", "{\"status\":\"finished\",\"winner\":{\"team\":0},\"days\":1,\"duration\":-1}" },
    };

    [Theory]
    [MemberData(nameof(BadMetadata))]
    public async Task Upload_RejectsMetadataThatCannotBeStored(string field, string json)
    {
        var metadata = Metadata("g1");
        metadata[field] = JsonNode.Parse(json);

        var response = await GameServer().PostAsync("/api/archives", Upload(metadata, Archive()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.ArchiveStore.Objects);
    }

    [Fact]
    public async Task Upload_RejectsAnArchiveThatIsNotZstd()
    {
        var response = await GameServer().PostAsync("/api/archives",
            Upload(Metadata("g1"), Encoding.UTF8.GetBytes("{\"type\":\"header\"}\n")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.ArchiveStore.Objects);
    }

    [Fact]
    public async Task Upload_RejectsARequestWithoutTheArchivePart()
    {
        var content = new MultipartFormDataContent { { new StringContent(Metadata("g1").ToJsonString()), "metadata" } };

        var response = await GameServer().PostAsync("/api/archives", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Upload_RejectsAJsonBody()
    {
        var response = await GameServer().PostAsJsonAsync("/api/archives", new { game = "g1" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Routes_AnswerServiceUnavailable_WhileStorageIsNotConfigured()
    {
        await using var factory = new GameApiFactory(archiveStoreConfigured: false);
        var server = factory.CreateClient();
        server.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.GameServerApiKey);
        var lobby = factory.CreateClient();
        lobby.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", factory.LobbyApiKey);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await server.PostAsync("/api/archives", Upload(Metadata("g1"), Archive()))).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await lobby.GetAsync("/api/archives")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await server.GetAsync("/api/archives/g1")).StatusCode);
    }

    [Fact]
    public async Task Upload_OfARealArchive_RoundTripsByteForByte()
    {
        // game-1 from the Game repo's replay-samples, with the metadata its own header and end line carry.
        var archive = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Archives", "Fixtures", "game-1.archive.jsonl.zst"));
        var metadata = new JsonObject
        {
            ["game"] = "game-1",
            ["archiveFormat"] = "1.0",
            ["engine"] = "0.7.0",
            ["mode"] = "oneVsOne",
            ["createdAt"] = 1767225600000,
            ["startedAt"] = 1767225642000,
            ["endedAt"] = 1767225938987,
            ["seats"] = JsonNode.Parse("""
                [{"name":"Sample player 0","account":"sample-account-0","bot":"deck:zhen-zephyr"},
                 {"name":"Sample player 1","account":"sample-account-1","bot":"deck:moyo-silk"}]
                """),
            ["result"] = JsonNode.Parse("""
                {"status":"finished","winner":{"team":0,"winners":[0],"reason":"checkVictory"},"days":4,"steps":45,"duration":296987}
                """),
        };

        var upload = await GameServer().PostAsync("/api/archives", Upload(metadata, archive));
        var download = await GameServer().GetAsync("/api/archives/game-1");

        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        Assert.Equal(archive, await download.Content.ReadAsByteArrayAsync());
        var list = await (await Lobby().GetAsync("/api/archives?account=sample-account-0")).Content.ReadFromJsonAsync<ArchiveListResponse>();
        var game = Assert.Single(list!.Games);
        Assert.Equal(4, game.Days);
        Assert.Equal(296987, game.DurationMs);
        Assert.Equal(["deck:zhen-zephyr", "deck:moyo-silk"], game.Seats.Select(s => s.Bot));
        Assert.Equal([true, false], game.Seats.Select(s => s.Winner));
    }

    // --- GET /api/archives --------------------------------------------------

    [Fact]
    public async Task List_ReturnsUnauthorized_WithoutTheLobbyKey()
    {
        await Store("g1", endedAt: 1767226555000, Alice, Bob);

        var anonymous = _factory.CreateClient();
        var wrongKey = _factory.CreateClient();
        wrongKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-key");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/archives")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrongKey.GetAsync("/api/archives")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GameServer().GetAsync("/api/archives")).StatusCode);
    }

    [Fact]
    public async Task Download_ReturnsUnauthorized_WithoutTheGameServerKey()
    {
        // The lobby lists, the game server loads: the file never passes through the lobby.
        await Store("g1", endedAt: 1767226555000, Alice, Bob);

        var anonymous = _factory.CreateClient();
        var wrongKey = _factory.CreateClient();
        wrongKey.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-key");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/archives/g1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrongKey.GetAsync("/api/archives/g1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Lobby().GetAsync("/api/archives/g1")).StatusCode);
    }

    [Theory]
    [InlineData("/api/archives")]
    [InlineData("/api/archives/g1")]
    public async Task Reads_ReturnUnauthorized_ForAKeycloakToken(string path)
    {
        // Who may read a game is the lobby's call, not a token's: GameApi takes no player token on these routes.
        await Store("g1", endedAt: 1767226555000, Alice, Bob);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", JwtTokenHelper.GenerateToken());

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task List_ReturnsEveryGame_NewestFirst_WithItsResultAndSeats()
    {
        await Store("older", endedAt: 1767226555000, Alice, Bob);
        await Store("newer", endedAt: 1767300000000, Carol, Alice);

        var list = await (await Lobby().GetAsync("/api/archives")).Content.ReadFromJsonAsync<ArchiveListResponse>();

        Assert.NotNull(list);
        Assert.Equal(2, list.TotalCount);
        Assert.Equal(["newer", "older"], list.Games.Select(g => g.Game));
        var newer = list.Games[0];
        Assert.Equal("finished", newer.Status);
        Assert.Equal((short)0, newer.Winner);
        Assert.Equal("checkVictory", newer.EndReason);
        Assert.Equal("Frontier", newer.Format);
        Assert.Equal([Carol, Alice], newer.Seats.Select(s => s.Account));
        Assert.Equal(["Carol", "Alice"], newer.Seats.Select(s => s.Name));
        Assert.Equal([0, 1], newer.Seats.Select(s => s.Seat));
        Assert.Equal([0, 1], newer.Seats.Select(s => s.Team));
        Assert.Equal([true, false], newer.Seats.Select(s => s.Winner));
        Assert.Equal(DeckfmtCodec.EncodeList(AxDeck), newer.Seats[0].Deck);
    }

    [Fact]
    public async Task List_OfOneAccount_HoldsOnlyItsGames()
    {
        await Store("older", endedAt: 1767226555000, Alice, Bob);
        await Store("newer", endedAt: 1767300000000, Carol, Alice);
        await Store("not-alices", endedAt: 1767400000000, Bob, Carol);

        var list = await (await Lobby().GetAsync($"/api/archives?account={Alice}")).Content.ReadFromJsonAsync<ArchiveListResponse>();

        Assert.Equal(2, list!.TotalCount);
        Assert.Equal(["newer", "older"], list.Games.Select(g => g.Game));
    }

    [Fact]
    public async Task List_Pages()
    {
        for (var i = 0; i < 3; i++)
        {
            await Store($"g{i}", endedAt: 1767226555000 + i, Alice, Bob);
        }

        var list = await (await Lobby().GetAsync("/api/archives?page=2&pageSize=2")).Content.ReadFromJsonAsync<ArchiveListResponse>();

        Assert.Equal(3, list!.TotalCount);
        Assert.Equal(["g0"], list.Games.Select(g => g.Game));
    }

    [Theory]
    [InlineData(2147483647, 100)]
    [InlineData(50000000, 50)]
    public async Task List_OverflowPage_ReturnsEmptyOkPage(int page, int pageSize)
    {
        await Store("g0", endedAt: 1767226555000, Alice, Bob);

        var response = await Lobby().GetAsync($"/api/archives?page={page}&pageSize={pageSize}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await response.Content.ReadFromJsonAsync<ArchiveListResponse>();
        Assert.NotNull(list);
        Assert.Equal(1, list.TotalCount);
        Assert.Empty(list.Games);
    }

    [Fact]
    public async Task Archives_RejectsNullBytes_InQuery()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Lobby().GetAsync("/api/archives?account=%00")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Lobby().GetAsync("/api/archives?account=alice%00bob")).StatusCode);
    }

    // --- GET /api/archives/{gameId} ----------------------------------------

    [Fact]
    public async Task Download_ServesTheArchiveAsStored()
    {
        var archive = await Store("g1", endedAt: 1767226555000, Alice, Bob);

        var response = await GameServer().GetAsync("/api/archives/g1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zstd", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("g1.archive.jsonl.zst", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName);
        Assert.Equal(archive, await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("a.b")]
    public async Task Download_OfAnUnknownGame_IsNotFound(string gameId)
    {
        var response = await GameServer().GetAsync($"/api/archives/{gameId}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // --- helpers ------------------------------------------------------------

    private HttpClient GameServer()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.GameServerApiKey);
        return client;
    }

    private HttpClient Lobby()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _factory.LobbyApiKey);
        return client;
    }

    private async Task<GameV2?> FindGame(string gameId)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GameApiDbContext>();
        return await db.GamesV2.Include(g => g.Players).AsNoTracking().SingleOrDefaultAsync(g => g.GameId == gameId);
    }

    private async Task<GameV2> StoredGame(string gameId) =>
        await FindGame(gameId) ?? throw new Xunit.Sdk.XunitException($"Game {gameId} was not stored.");

    private async Task<byte[]> Store(string gameId, long endedAt, string firstAccount, string secondAccount)
    {
        var archive = Archive(seed: gameId.GetHashCode());
        var metadata = Metadata(gameId, endedAt, [(firstAccount, NameOf(firstAccount)), (secondAccount, NameOf(secondAccount))]);
        var response = await GameServer().PostAsync("/api/archives", Upload(metadata, archive));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return archive;
    }

    private static string NameOf(string account) => account switch
    {
        Alice => "Alice",
        Bob => "Bob",
        Carol => "Carol",
        Dan => "Dan",
        _ => account,
    };

    /// <summary>
    /// Metadata as the game server would send it: the archive's header and end line's (the end line as
    /// <c>result</c>, as it is), plus what the lobby knows. Seats play the AX deck, then the BR deck, in turn.
    /// </summary>
    private static JsonObject Metadata(string gameId, long endedAt = 1767226555000, (string Account, string Name)[]? seats = null)
    {
        seats ??= [(Alice, "Alice"), (Bob, "Bob")];

        return new JsonObject
        {
            ["game"] = gameId,
            ["archiveFormat"] = "1.0",
            ["engine"] = "0.7.0",
            ["mode"] = "oneVsOne",
            ["format"] = "Frontier",
            ["private"] = false,
            ["createdAt"] = 1767225600000,
            ["startedAt"] = 1767225642000,
            ["endedAt"] = endedAt,
            ["seats"] = new JsonArray(seats.Select((s, i) => (JsonNode)new JsonObject
            {
                ["name"] = s.Name,
                ["account"] = s.Account,
                ["deck"] = i % 2 == 0 ? AxDeck : BrDeck,
            }).ToArray()),
            ["result"] = JsonNode.Parse("""
                {"status":"finished","winner":{"team":0,"winners":[0],"reason":"checkVictory"},"days":6,"steps":74,"duration":912345}
                """),
        };
    }

    /// <summary>Valid zstd-compressed NDJSON archive starting with a header line, optionally padded to an exact compressed size via an RFC 8878 skippable frame.</summary>
    private static byte[] Archive(int seed = 0, int? size = null)
    {
        var payload = Encoding.UTF8.GetBytes($"{{\"type\":\"header\",\"format\":\"1.0\",\"seed\":{seed}}}\n{{\"type\":\"end\",\"status\":\"finished\"}}\n");
        byte[] compressed;
        using (var compressor = new Compressor(3))
        {
            compressed = compressor.Wrap(payload).ToArray();
        }

        if (size is not { } targetSize)
        {
            return compressed;
        }

        if (targetSize < compressed.Length + 8)
        {
            throw new ArgumentOutOfRangeException(nameof(size), $"targetSize ({targetSize}) must be at least {compressed.Length + 8}.");
        }

        var result = new byte[targetSize];
        Buffer.BlockCopy(compressed, 0, result, 0, compressed.Length);
        var padOffset = compressed.Length;
        var padDataLen = targetSize - compressed.Length - 8;
        // RFC 8878 §3.1.2 skippable frame (magic 0x184D2A50 little-endian + 4-byte LE payload length + payload).
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(padOffset, 4), 0x184D2A50u);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(padOffset + 4, 4), (uint)padDataLen);
        new Random(seed).NextBytes(result.AsSpan(padOffset + 8, padDataLen));
        return result;
    }

    private static MultipartFormDataContent Upload(JsonObject metadata, byte[] archive)
    {
        var file = new ByteArrayContent(archive);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zstd");
        return new MultipartFormDataContent
        {
            { new StringContent(metadata.ToJsonString(), Encoding.UTF8, "application/json"), "metadata" },
            // The part's file name is not read: the game id comes from the metadata.
            { file, "archive", "game.archive.jsonl.zst" },
        };
    }
}
