using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;

namespace TayOs.Provider.Noaa;

internal sealed class RadarImageCache(TimeProvider clock) : IRadarImageReader, IDisposable
{
    private readonly MemoryCache _images = new(new MemoryCacheOptions
    {
        SizeLimit = 32 * 1024 * 1024,
        Clock = new CacheClock(clock),
    });
    private readonly ConcurrentDictionary<string, Guid> _rasters = new(StringComparer.Ordinal);

    public ReadOnlyMemory<byte>? ReadCachedPng(Guid key) =>
        _images.TryGetValue(key, out Image? image) ? image?.Png : null;

    internal Image? FindRaster(string raster) =>
        _rasters.TryGetValue(raster, out var key) && _images.TryGetValue(key, out Image? image) ? image : null;

    internal Image? Store(string raster, ReadOnlyMemory<byte> png, bool precipitation, TimeSpan lifetime)
    {
        var key = Guid.NewGuid();
        var image = new Image($"{IRadarImageReader.RoutePrefix}/{key:D}", png, precipitation);
        _rasters[raster] = key;
        var entry = new MemoryCacheEntryOptions { Size = png.Length, AbsoluteExpirationRelativeToNow = lifetime };
        // An older entry's eviction must not remove the lookup for a refreshed raster.
        entry.RegisterPostEvictionCallback((_, _, _, _) => _rasters.TryRemove(new(raster, key)));
        _images.Set(key, image, entry);
        return FindRaster(raster);
    }

    public void Dispose() => _images.Dispose();

    internal sealed record Image(string Url, ReadOnlyMemory<byte> Png, bool Precipitation);

    private sealed class CacheClock(TimeProvider clock) : ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }
}
