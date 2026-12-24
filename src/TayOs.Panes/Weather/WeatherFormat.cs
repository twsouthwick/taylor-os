using System.Globalization;
using TayOs.Models;

namespace TayOs.Components.Panes.Weather;

/// <summary>Formats metric provider readings in the owner's units and place times in the place's time zone.</summary>
public static class WeatherFormat
{
    public const string Unavailable = "Unavailable";

    public static string Temperature(double? celsius, TemperatureUnit unit, bool whole = false) => celsius switch
    {
        null => Unavailable,
        { } value when unit == TemperatureUnit.Fahrenheit => Number(value * 9 / 5 + 32, whole ? "0" : "0.#", "°F"),
        { } value => Number(value, whole ? "0" : "0.#", "°C"),
    };

    public static string Wind(double? kilometresPerHour, TemperatureUnit unit) => kilometresPerHour switch
    {
        null => Unavailable,
        { } value when unit == TemperatureUnit.Fahrenheit => Number(value / 1.609344, "0", "mph"),
        { } value => Number(value, "0.#", "km/h"),
    };

    public static string Precipitation(double? millimetres, TemperatureUnit unit) => millimetres switch
    {
        null => Unavailable,
        { } value when unit == TemperatureUnit.Fahrenheit => Number(value / 25.4, "0.##", "in"),
        { } value => Number(value, "0.#", "mm"),
    };

    public static string Percent(double? value) => value is { } percent ? Number(percent, "0", "%") : Unavailable;

    public static DateTimeOffset Local(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>The place's clock time. Repeated times when clocks go back also show their UTC offset.</summary>
    public static string Time(DateTimeOffset instant, TimeZoneInfo zone, string format = "HH:mm")
    {
        var local = Local(instant, zone);
        var text = local.ToString(format, CultureInfo.InvariantCulture);
        return zone.IsAmbiguousTime(instant) ? $"{text} (UTC{local:zzz})" : text;
    }

    public static string Day(DateOnly date) => date.ToString("ddd d MMM", CultureInfo.InvariantCulture);

    public static string UnitLabel(TemperatureUnit unit) => unit == TemperatureUnit.Fahrenheit ? "°F" : "°C";

    internal static string PlaceName(WeatherLocation location) => string.Join(", ",
        new[] { location.City, location.Region, location.Country }
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase));

    private static string Number(double value, string format, string unit)
    {
        var text = value.ToString(format, CultureInfo.InvariantCulture);
        return $"{(text == "-0" ? "0" : text)} {unit}";
    }
}
