using System.Text;
using GameApi.Archives;
using ZstdSharp;

namespace GameApi.Tests.Archives;

public sealed class ArchiveUnitTests
{
    [Theory]
    [InlineData("3f9a01c2", true)]
    [InlineData("game_01-B", true)]
    [InlineData("", false)]
    [InlineData("../x", false)]
    [InlineData("a/b", false)]
    [InlineData("a.b", false)]
    [InlineData("g1\n", false)]
    [InlineData("g1 ", false)]
    public void GameIds_AreFileNamesOnly(string gameId, bool valid) =>
        Assert.Equal(valid, ArchiveMetadataValidation.IsValidGameId(gameId));

    [Fact]
    public void GameIds_AreAtMost64Characters()
    {
        Assert.True(ArchiveMetadataValidation.IsValidGameId(new string('a', 64)));
        Assert.False(ArchiveMetadataValidation.IsValidGameId(new string('a', 65)));
    }

    [Fact]
    public void Zstd_IsRecognisedByItsMagicNumber()
    {
        Assert.True(ArchiveMetadataValidation.LooksLikeZstd([0x28, 0xB5, 0x2F, 0xFD, 0x00]));
        Assert.False(ArchiveMetadataValidation.LooksLikeZstd([0x1F, 0x8B, 0x08, 0x00]));
        Assert.False(ArchiveMetadataValidation.LooksLikeZstd([0x28]));
    }

    [Fact]
    public void ValidateArchive_AcceptsRealFixtureAndMinimalHeader_RejectsCorruptTruncatedGarbageBombAndBadJson()
    {
        var realArchive = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Archives", "Fixtures", "game-1.archive.jsonl.zst"));
        Assert.Null(ArchiveMetadataValidation.ValidateArchive(realArchive));

        byte[] validMinimal;
        using (var c = new Compressor(3))
        {
            validMinimal = c.Wrap(Encoding.UTF8.GetBytes("{\"type\":\"header\",\"format\":\"1.0\"}\n")).ToArray();
        }
        Assert.Null(ArchiveMetadataValidation.ValidateArchive(validMinimal));

        // Corrupt zstd frame with valid 4-byte magic.
        Assert.NotNull(ArchiveMetadataValidation.ValidateArchive([0x28, 0xB5, 0x2F, 0xFD, 0xDE, 0xAD, 0xBE, 0xEF]));

        // Truncated valid frame.
        Assert.NotNull(ArchiveMetadataValidation.ValidateArchive(validMinimal[..^2]));

        // Trailing garbage after a valid frame.
        Assert.NotNull(ArchiveMetadataValidation.ValidateArchive([.. validMinimal, 0xDE, 0xAD, 0xBE, 0xEF]));

        // Empty uncompressed stream.
        using (var c = new Compressor(3))
        {
            Assert.NotNull(ArchiveMetadataValidation.ValidateArchive(c.Wrap(ReadOnlySpan<byte>.Empty)));
            Assert.NotNull(ArchiveMetadataValidation.ValidateArchive(c.Wrap(Encoding.UTF8.GetBytes("not json\n"))));
            Assert.NotNull(ArchiveMetadataValidation.ValidateArchive(c.Wrap(Encoding.UTF8.GetBytes("{\"type\":\"other\"}\n"))));
            Assert.NotNull(ArchiveMetadataValidation.ValidateArchive(c.Wrap(Encoding.UTF8.GetBytes("[1,2,3]\n"))));
        }

        // Decompression bomb exceeding limit.
        byte[] bomb;
        using (var c = new Compressor(3))
        {
            var data = new byte[2 * 1024 * 1024];
            var hdr = Encoding.UTF8.GetBytes("{\"type\":\"header\"}\n");
            Buffer.BlockCopy(hdr, 0, data, 0, hdr.Length);
            bomb = c.Wrap(data).ToArray();
        }
        Assert.NotNull(ArchiveMetadataValidation.ValidateArchive(bomb, maxUncompressedBytes: 1024 * 1024));
    }

    [Fact]
    public async Task FileSystemStore_WritesAndReadsBackTheSameBytes()
    {
        var directory = Path.Combine(Path.GetTempPath(), "gameapi-archives-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileSystemArchiveStore(directory);
            byte[] bytes = [0x28, 0xB5, 0x2F, 0xFD, 1, 2, 3];

            await store.PutAsync("g1.archive.jsonl.zst", bytes, CancellationToken.None);
            await using var read = await store.OpenReadAsync("g1.archive.jsonl.zst", CancellationToken.None);
            using var copy = new MemoryStream();
            await read!.CopyToAsync(copy);

            Assert.Equal(bytes, copy.ToArray());
            Assert.Null(await store.OpenReadAsync("other.archive.jsonl.zst", CancellationToken.None));
            Assert.Single(Directory.GetFiles(directory)); // no temporary file left behind
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("", typeof(UnconfiguredArchiveStore))]
    [InlineData(null, typeof(UnconfiguredArchiveStore))]
    [InlineData("filesystem", typeof(FileSystemArchiveStore))]
    [InlineData("S3", typeof(S3ArchiveStore))]
    public void Storage_IsChosenByConfiguration(string? storage, Type expected)
    {
        var options = new ArchiveStorageOptions
        {
            Storage = storage,
            Directory = Path.GetTempPath(),
            S3 = { ServiceUrl = "https://s3.fr-par.scw.cloud", Region = "fr-par", Bucket = "b", AccessKey = "k", SecretKey = "s" },
        };

        Assert.IsType(expected, ArchiveStorageRegistration.Create(options));
    }

    [Theory]
    [InlineData("s3")]
    [InlineData("filesystem")]
    [InlineData("ftp")]
    public void Storage_MisconfiguredFailsAtStartup(string storage) =>
        Assert.Throws<InvalidOperationException>(() => ArchiveStorageRegistration.Create(new ArchiveStorageOptions { Storage = storage }));

    [Fact]
    public void AnArchiveIsAtMost200KB_ByDefault() =>
        Assert.Equal(200 * 1024, new ArchiveStorageOptions().MaxArchiveBytes);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public void ASeatsTeam_IsNumberedAsTheWinner(int seat, int team) =>
        Assert.Equal(team, ArchiveMetadataValidation.TeamOf(seat));
}
