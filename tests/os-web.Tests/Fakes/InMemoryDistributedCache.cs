using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Distributed;

namespace TayOs.Tests.Fakes;

/// <summary>
/// A network-free stand-in for Redis. HybridCache ignores <c>MemoryDistributedCache</c> as its L2, so tests use
/// this instead. Entries and their options are exposed so tests can tamper with stored bytes and check TTLs.
/// </summary>
internal sealed class InMemoryDistributedCache : IDistributedCache
{
    public ConcurrentDictionary<string, (byte[] Value, DistributedCacheEntryOptions Options)> Entries { get; } = new();
    public bool Unavailable { get; set; }
    public int Calls => calls;
    private int calls;

    public byte[]? Get(string key) => Throw() ?? (Entries.TryGetValue(key, out var entry) ? entry.Value : null);
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));
    public void Refresh(string key) => Throw();
    public Task RefreshAsync(string key, CancellationToken token = default) { Throw(); return Task.CompletedTask; }
    public void Remove(string key) { Throw(); Entries.TryRemove(key, out _); }
    public Task RemoveAsync(string key, CancellationToken token = default) { Remove(key); return Task.CompletedTask; }
    public void Set(string key, byte[] value, DistributedCacheEntryOptions options) { Throw(); Entries[key] = (value.ToArray(), options); }
    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
        Set(key, value, options);
        return Task.CompletedTask;
    }

    private byte[]? Throw()
    {
        Interlocked.Increment(ref calls);
        return Unavailable ? throw new IOException("Synthetic cache outage.") : null;
    }
}
