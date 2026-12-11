using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace GameApi.Archives;

/// <summary>
/// Where game archives live: one object per game, keyed by its file name
/// (<c>&lt;game id&gt;.archive.jsonl.zst</c>), holding the bytes exactly as the
/// game server wrote them -- never recompressed (Altered-Re-Union/GameApi#5,
/// AlteredOps#44). The metadata lives in the database, not here.
/// </summary>
public interface IArchiveStore
{
    /// <summary>False while <c>Archives:Storage</c> is unset: the archive routes answer 503 instead of failing at startup.</summary>
    bool IsConfigured { get; }

    Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    /// <summary>The object's bytes, or null when no object has that key.</summary>
    Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken);
}

public sealed class ArchiveStorageOptions
{
    public const string SectionName = "Archives";

    /// <summary><c>s3</c> (the Object Storage bucket), <c>filesystem</c> (a local folder, for development), or empty (archives disabled).</summary>
    public string? Storage { get; set; }

    /// <summary>The folder <c>filesystem</c> storage writes to.</summary>
    public string? Directory { get; set; }

    public S3Options S3 { get; set; } = new();

    /// <summary>
    /// The largest archive accepted, compressed, in bytes: 200 KB by default, 12 to 15 times an ordinary game's
    /// (a game of 150 actions is about 14 KB, game-archive-format.md, section 11). A larger one is refused with 413.
    /// </summary>
    public long MaxArchiveBytes { get; set; } = 200 * 1024;

    public sealed class S3Options
    {
        /// <summary>The S3-compatible endpoint, e.g. <c>https://s3.fr-par.scw.cloud</c>.</summary>
        public string? ServiceUrl { get; set; }

        public string? Region { get; set; }

        public string? Bucket { get; set; }

        public string? AccessKey { get; set; }

        public string? SecretKey { get; set; }

        /// <summary>A prefix put before every key, e.g. <c>archives/</c>. Empty by default: the bucket holds archives only.</summary>
        public string? KeyPrefix { get; set; }
    }
}

public static class ArchiveStorageRegistration
{
    public static IArchiveStore Create(ArchiveStorageOptions options)
    {
        switch (options.Storage?.Trim().ToLowerInvariant())
        {
            case null or "":
                return new UnconfiguredArchiveStore();
            case "filesystem":
                if (string.IsNullOrWhiteSpace(options.Directory))
                {
                    throw new InvalidOperationException("Archives:Directory is required when Archives:Storage is 'filesystem'.");
                }

                return new FileSystemArchiveStore(options.Directory);
            case "s3":
                var s3 = options.S3;
                if (string.IsNullOrWhiteSpace(s3.ServiceUrl) || string.IsNullOrWhiteSpace(s3.Bucket)
                    || string.IsNullOrWhiteSpace(s3.AccessKey) || string.IsNullOrWhiteSpace(s3.SecretKey))
                {
                    throw new InvalidOperationException(
                        "Archives:S3:ServiceUrl, Bucket, AccessKey and SecretKey are required when Archives:Storage is 's3'.");
                }

                return new S3ArchiveStore(s3);
            default:
                throw new InvalidOperationException($"Archives:Storage '{options.Storage}' is not one of 's3', 'filesystem' or empty.");
        }
    }
}

/// <summary>Archives disabled: nothing is stored, the routes answer 503.</summary>
public sealed class UnconfiguredArchiveStore : IArchiveStore
{
    public bool IsConfigured => false;

    public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Archive storage is not configured (Archives:Storage).");

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Archive storage is not configured (Archives:Storage).");
}

/// <summary>A local folder: for a developer's machine, never for preprod or prod.</summary>
public sealed class FileSystemArchiveStore(string directory) : IArchiveStore
{
    public bool IsConfigured => true;

    public async Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        System.IO.Directory.CreateDirectory(directory);
        var path = PathOf(key);
        // Through a temporary file and a rename, as the game server writes its own folder: a reader never sees half a file.
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllBytesAsync(temporary, content.ToArray(), cancellationToken);
        File.Move(temporary, path, overwrite: true);
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        return Task.FromResult<Stream?>(File.Exists(path) ? File.OpenRead(path) : null);
    }

    // Keys are built from validated game ids (ArchiveMetadata.IsValidGameId), never from raw input.
    private string PathOf(string key) => Path.Combine(directory, key);
}

/// <summary>The Object Storage bucket (Scaleway, S3-compatible), with GameApi's own keys.</summary>
public sealed class S3ArchiveStore : IArchiveStore
{
    private const string ContentType = "application/zstd";

    private readonly AmazonS3Client _client;
    private readonly string _bucket;
    private readonly string _keyPrefix;

    public S3ArchiveStore(ArchiveStorageOptions.S3Options options)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = options.ServiceUrl,
            ForcePathStyle = true,
            // AWS SDK v4 adds flexible checksums to every request by default, which S3-compatible
            // stores (Scaleway included) do not all accept: only send them where the API requires one.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        if (!string.IsNullOrWhiteSpace(options.Region))
        {
            config.AuthenticationRegion = options.Region;
        }

        _client = new AmazonS3Client(new BasicAWSCredentials(options.AccessKey, options.SecretKey), config);
        _bucket = options.Bucket!;
        _keyPrefix = options.KeyPrefix ?? "";
    }

    public bool IsConfigured => true;

    public async Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(content.ToArray(), writable: false);
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucket,
            Key = _keyPrefix + key,
            InputStream = stream,
            ContentType = ContentType,
            UseChunkEncoding = false,
            AutoCloseStream = false,
        }, cancellationToken);
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.GetObjectAsync(_bucket, _keyPrefix + key, cancellationToken);
            return response.ResponseStream;
        }
        catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}
