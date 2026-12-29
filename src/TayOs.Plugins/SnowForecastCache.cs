using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;

namespace TayOs.Plugins;

/// <summary>Bounded, process-local cache of public forecast data shared across owners, not provider grants.</summary>
public sealed class SnowForecastCache<TKey, TValue>(TimeProvider clock, TimeSpan lifetime) : IDisposable where TKey : notnull
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 1024, Clock = new CacheClock(clock) });
    private readonly SemaphoreSlim[] _stripes = [.. Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1))];

    public async Task<TValue> GetAsync(TKey key, Func<CancellationToken, Task<TValue>> fetch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_cache.TryGetValue<TValue>(key, out var cached))
            return cached!;

        var gate = _stripes[(int)((uint)key.GetHashCode() % (uint)_stripes.Length)];
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue<TValue>(key, out cached))
                return cached!;
            var value = await fetch(ct);
            _cache.Set(key, value, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = lifetime });
            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        _cache.Dispose();
        foreach (var gate in _stripes)
            gate.Dispose();
    }

    private sealed class CacheClock(TimeProvider clock) : ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }
}
