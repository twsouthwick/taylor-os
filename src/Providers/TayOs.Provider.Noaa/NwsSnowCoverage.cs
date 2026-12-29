using System.Text.Json;

namespace TayOs.Provider.Noaa;

internal static class NwsSnowCoverage
{
    // NOAA/NWS public forecast zones, release z_16ap26 (2026-04-16); see the developer guide for derivation.
    private const string ResourceName = "TayOs.Provider.Noaa.NwsSnowCoverage.z_16ap26.json";
    private static readonly Polygon[] Outlines = Load();

    internal static bool Covers(double latitude, double longitude) =>
        Outlines.Any(outline => outline.Contains(longitude, latitude));

    private static Polygon[] Load()
    {
        using var stream = typeof(NwsSnowCoverage).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The NWS snow coverage resource is missing.");
        var polygons = JsonSerializer.Deserialize<double[][][][]>(stream)
            ?? throw new InvalidDataException("The NWS snow coverage resource is empty.");
        return [.. polygons.Select(rings => new Polygon(rings))];
    }

    private sealed class Polygon(double[][][] rings)
    {
        private readonly double _west = rings[0].Min(point => point[0]);
        private readonly double _east = rings[0].Max(point => point[0]);
        private readonly double _south = rings[0].Min(point => point[1]);
        private readonly double _north = rings[0].Max(point => point[1]);

        internal bool Contains(double x, double y) => x > _west && x < _east && y > _south && y < _north
            && InRing(rings[0], x, y) && !rings.Skip(1).Any(hole => InRing(hole, x, y));

        private static bool InRing(double[][] ring, double x, double y)
        {
            var inside = false;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                var a = ring[i];
                var b = ring[j];
                if ((a[1] > y) != (b[1] > y) && x < (b[0] - a[0]) * (y - a[1]) / (b[1] - a[1]) + a[0])
                    inside = !inside;
            }
            return inside;
        }
    }
}
