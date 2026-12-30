using System.Collections.Concurrent;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>A process-local shared cache keyed by feature, scope and identifier. Entries never expire.</summary>
public sealed class InMemorySharedCache : ISharedCache
{
    private readonly ConcurrentDictionary<(CacheFeature, CacheScope, string), object?> _entries = new();
    private readonly ConcurrentDictionary<(CacheFeature, CacheScope, string), Lazy<Task<object?>>> _pending = new();

    public int Count => _entries.Count;

    /// <summary>Runs the factory once for concurrent callers of a key; they all get its value or its exception.</summary>
    public async ValueTask<T> GetOrCreateAsync<T>(CacheFeature feature, CacheScope scope, string identifier,
        Func<CancellationToken, ValueTask<T>> factory, TimeSpan? timeToLive = null, CancellationToken ct = default)
    {
        var key = (feature, scope, identifier);
        if (_entries.TryGetValue(key, out var cached) && cached is T value)
            return value;
        var pending = _pending.GetOrAdd(key, missing => new(async () =>
        {
            try
            {
                var created = await factory(ct);
                _entries[key] = created;
                return created;
            }
            finally
            {
                _pending.TryRemove(key, out _);
            }
        }));
        return (T)(await pending.Value)!;
    }

    public ValueTask<T?> TryGetAsync<T>(CacheFeature feature, CacheScope scope, string identifier, CancellationToken ct = default)
        where T : class =>
        ValueTask.FromResult(_entries.TryGetValue((feature, scope, identifier), out var cached) ? cached as T : null);

    public ValueTask SetAsync<T>(CacheFeature feature, CacheScope scope, string identifier, T value,
        TimeSpan? timeToLive = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _entries[(feature, scope, identifier)] = value;
        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(CacheFeature feature, CacheScope scope, string identifier, CancellationToken ct = default)
    {
        _entries.TryRemove((feature, scope, identifier), out _);
        return ValueTask.CompletedTask;
    }
}
