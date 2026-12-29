using System.Text.Json;

namespace TayOs.Plugins;

/// <summary>A GeoJSON Polygon or MultiPolygon, with longitude first and boundaries included.</summary>
public sealed class AvalancheZoneGeometry
{
    private readonly Point[][][] _polygons;

    private AvalancheZoneGeometry(Point[][][] polygons) => _polygons = polygons;

    public static AvalancheZoneGeometry Parse(JsonElement geometry)
    {
        try
        {
            return ParseGeometry(geometry);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or FormatException)
        {
            throw new InvalidDataException("A forecast zone has malformed GeoJSON geometry.", ex);
        }
    }

    private static AvalancheZoneGeometry ParseGeometry(JsonElement geometry)
    {
        var coordinates = geometry.GetProperty("coordinates");
        Point[][][] polygons = geometry.GetProperty("type").GetString() switch
        {
            "Polygon" => [ParsePolygon(coordinates)],
            "MultiPolygon" => [.. coordinates.EnumerateArray().Select(ParsePolygon)],
            _ => throw new InvalidDataException("A forecast zone must be a Polygon or MultiPolygon."),
        };
        if (polygons.Length == 0)
            throw new InvalidDataException("A forecast zone has no polygons.");
        return new(polygons);
    }

    public bool Contains(double latitude, double longitude)
    {
        var point = new Point(longitude, latitude);
        foreach (var polygon in _polygons)
        {
            var shell = Locate(polygon[0], point);
            if (shell == Location.Boundary)
                return true;
            if (shell == Location.Outside)
                continue;

            var hole = Location.Outside;
            for (var i = 1; i < polygon.Length && hole == Location.Outside; i++)
                hole = Locate(polygon[i], point);
            if (hole != Location.Inside)
                return true;
        }
        return false;
    }

    private static Point[][] ParsePolygon(JsonElement coordinates)
    {
        Point[][] rings = [.. coordinates.EnumerateArray().Select(ring => ring.EnumerateArray().Select(ParsePoint).ToArray())];
        if (rings.Length == 0 || rings.Any(ring => ring.Length < 4 || ring[0] != ring[^1]))
            throw new InvalidDataException("A forecast zone has an invalid linear ring.");
        return rings;
    }

    private static Point ParsePoint(JsonElement position)
    {
        var longitude = position[0].GetDouble();
        var latitude = position[1].GetDouble();
        if (longitude is not (>= -180 and <= 180) || latitude is not (>= -90 and <= 90))
            throw new InvalidDataException("A forecast zone has an invalid position.");
        return new(longitude, latitude);
    }

    private static Location Locate(Point[] ring, Point point)
    {
        var inside = false;
        for (var i = 1; i < ring.Length; i++)
        {
            var (a, b) = (ring[i - 1], ring[i]);
            if (point.Y >= Math.Min(a.Y, b.Y) && point.Y <= Math.Max(a.Y, b.Y)
                && point.X >= Math.Min(a.X, b.X) && point.X <= Math.Max(a.X, b.X))
            {
                var cross = (b.X - a.X) * (point.Y - a.Y) - (b.Y - a.Y) * (point.X - a.X);
                if (Math.Abs(cross) <= 1e-10 * (Math.Abs(b.X - a.X) + Math.Abs(b.Y - a.Y)))
                    return Location.Boundary;
            }
            if ((a.Y > point.Y) != (b.Y > point.Y)
                && point.X < a.X + (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y))
                inside = !inside;
        }
        return inside ? Location.Inside : Location.Outside;
    }

    private readonly record struct Point(double X, double Y);
    private enum Location { Outside, Inside, Boundary }
}
