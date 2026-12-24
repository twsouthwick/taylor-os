namespace TayOs.Components.Panes.Weather;

internal sealed class WeatherOverviewMap
{
    private const double WorldWidth = 360;
    private const double WorldHeight = 180;
    private const double MinimumWidth = 36;
    private const double FitFraction = 0.70;
    private readonly double _left, _top, _width, _height, _start;

    public WeatherOverviewMap(IReadOnlyList<WeatherOverviewPlace> places)
    {
        var longitudes = places.Select(place => LongitudeX(place.Location.Longitude)).Order().ToArray();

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
        var north = places.Max(place => place.Location.Latitude);
        var south = places.Min(place => place.Location.Latitude);
        _width = Math.Max(MinimumWidth, Math.Max(westEastSpan, (north - south) * 2) / FitFraction);
        _height = _width / 2;
        _left = _start + (westEastSpan - _width) / 2;
        _top = (WorldHeight - north - south - _height) / 2;
    }

    public (double X, double Y) Position(double latitude, double longitude)
    {
        var x = LongitudeX(longitude);
        return (PercentX(x < _start ? x + WorldWidth : x), PercentY(90 - latitude));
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
