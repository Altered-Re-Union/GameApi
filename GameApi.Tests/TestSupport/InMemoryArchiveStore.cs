using System.Collections.Concurrent;
using GameApi.Archives;

namespace GameApi.Tests.TestSupport;

/// <summary>An archive store in memory, so tests can see what was written without an Object Storage bucket.</summary>
public sealed class InMemoryArchiveStore : IArchiveStore
{
    public ConcurrentDictionary<string, byte[]> Objects { get; } = new();

    public int Puts;

    public Func<string, CancellationToken, Task>? OnBeforePutAsync { get; set; }

    public bool IsConfigured => true;

    public async Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        if (OnBeforePutAsync is { } hook)
        {
            await hook(key, cancellationToken);
        }

        Interlocked.Increment(ref Puts);
        Objects[key] = content.ToArray();
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult<Stream?>(Objects.TryGetValue(key, out var bytes) ? new MemoryStream(bytes, writable: false) : null);
}
