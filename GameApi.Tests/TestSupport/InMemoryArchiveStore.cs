using System.Collections.Concurrent;
using GameApi.Archives;

namespace GameApi.Tests.TestSupport;

/// <summary>An archive store in memory, so tests can see what was written without an Object Storage bucket.</summary>
public sealed class InMemoryArchiveStore : IArchiveStore
{
    public ConcurrentDictionary<string, byte[]> Objects { get; } = new();

    public int Puts;

    public bool IsConfigured => true;

    public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Puts);
        Objects[key] = content.ToArray();
        return Task.CompletedTask;
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult<Stream?>(Objects.TryGetValue(key, out var bytes) ? new MemoryStream(bytes, writable: false) : null);
}
