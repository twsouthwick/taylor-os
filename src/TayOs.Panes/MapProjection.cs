namespace TayOs.Components.Panes;

internal sealed class MapProjection
{
    private const double WorldWidth = 360;
    private const double WorldHeight = 180;
    private const double FitFraction = 0.70;

    // Pins closer than this, as a share of the map, would overlap at phone width, so they share a cluster.
    private const double ClusterWidth = 16, ClusterHeight = 32;
    private readonly double _left, _top, _width, _height, _start;

    public MapProjection(IReadOnlyList<(double Latitude, double Longitude)> points, double minimumWidth = 36)
    {
        var longitudes = points.Select(point => LongitudeX(point.Longitude)).Order().ToArray();

        // Cut the longitude circle at the largest gap so neighboring places across the date line stay together.
        _start = longitudes[0];
        var gap = _start + WorldWidth - longitudes[^1];
        for (var i = 1; i < longitudes.Length; i++)
        {
            if (longitudes[i] - longitudes[i - 1] <= gap) continue;
            gap = longitudes[i] - longitudes[i - 1];
            _start = longitudes[i];
        }

        var westEastSpan = WorldWidth - gap;
        var north = points.Max(point => point.Latitude);
        var south = points.Min(point => point.Latitude);
        _width = Math.Max(minimumWidth, Math.Max(westEastSpan, (north - south) * 2) / FitFraction);
        _height = _width / 2;
        _left = _start + (westEastSpan - _width) / 2;
        _top = (WorldHeight - north - south - _height) / 2;
    }

    public (double X, double Y) Position(double latitude, double longitude)
    {
        var x = LongitudeX(longitude);
        return (PercentX(x < _start ? x + WorldWidth : x), PercentY(90 - latitude));
    }

    public IReadOnlyList<MapCluster<T>> Groups<T>(IEnumerable<T> items, Func<T, (double Latitude, double Longitude)> location)
    {
        var groups = items.Select(item =>
        {
            var (latitude, longitude) = location(item);
            var (x, y) = Position(latitude, longitude);
            return new MapCluster<T>(x, y, [item]);
        }).ToList();
        for (var merged = true; merged;)
        {
            merged = false;
            for (var i = 0; i < groups.Count && !merged; i++)
            for (var j = i + 1; j < groups.Count && !merged; j++)
            {
                if (Math.Abs(groups[i].X - groups[j].X) >= ClusterWidth || Math.Abs(groups[i].Y - groups[j].Y) >= ClusterHeight)
                    continue;
                var (a, b) = (groups[i], groups[j]);
                var count = a.Items.Count + b.Items.Count;
                groups[i] = new((a.X * a.Items.Count + b.X * b.Items.Count) / count,
                    (a.Y * a.Items.Count + b.Y * b.Items.Count) / count, [.. a.Items, .. b.Items]);
                groups.RemoveAt(j);
                merged = true;
            }
        }
        return groups;
    }

    public IEnumerable<(double X, double Y, double Width)> Outlines()
    {
        for (var x = Math.Floor(_left / WorldWidth) * WorldWidth; x < _left + _width; x += WorldWidth)
            yield return (PercentX(x), PercentY(0), WorldWidth / _width * 100);
    }

    private static double LongitudeX(double longitude) => (longitude + 180) % WorldWidth;
    private double PercentX(double x) => (x - _left) / _width * 100;
    private double PercentY(double y) => (y - _top) / _height * 100;
}

internal sealed record MapCluster<T>(double X, double Y, IReadOnlyList<T> Items);
