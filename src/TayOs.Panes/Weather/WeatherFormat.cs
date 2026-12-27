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

    /// <summary>
    /// Names the place's time zone for a forecast, or null when it has the device's current offset. An unknown device
    /// zone always shows the label. The label names the zone and its offset, never a raw zone ID.
    /// </summary>
    public static string? ZoneLabel(TimeZoneInfo zone, TimeZoneInfo? device, DateTimeOffset now, string place)
    {
        var offset = zone.GetUtcOffset(now);
        if (device is not null && device.GetUtcOffset(now) == offset)
            return null;
        var name = zone.IsDaylightSavingTime(now) ? zone.DaylightName : zone.StandardName;
        var readable = !string.IsNullOrWhiteSpace(name) && name != zone.Id && !name.Contains('/') && !name.StartsWith("GMT", StringComparison.Ordinal)
            ? name : $"{place} time";
        return $"Times in {readable} ({Offset(offset)}).";
    }

    /// <summary>A UTC offset such as "UTC−8", "UTC+5:30" or "UTC+0".</summary>
    public static string Offset(TimeSpan offset)
    {
        var sign = offset < TimeSpan.Zero ? "−" : "+";
        var value = offset.Duration();
        return value.Minutes == 0
            ? $"UTC{sign}{value.Hours.ToString(CultureInfo.InvariantCulture)}"
            : $"UTC{sign}{value.Hours.ToString(CultureInfo.InvariantCulture)}:{value.Minutes.ToString("00", CultureInfo.InvariantCulture)}";
    }

    public static string Day(DateOnly date) => date.ToString("ddd d MMM", CultureInfo.InvariantCulture);

    public static string UnitLabel(TemperatureUnit unit) => unit == TemperatureUnit.Fahrenheit ? "°F" : "°C";

    /// <summary>
    /// Provider text as received, except that text with letters but no lowercase letters, such as an NWS headline, is
    /// shown in sentence case.
    /// </summary>
    public static string SentenceCase(string text)
    {
        if (!text.Any(char.IsLetter) || text.Any(char.IsLower)) return text;
        var characters = text.ToLower(CultureInfo.InvariantCulture).ToCharArray();
        var start = true;
        for (var i = 0; i < characters.Length; i++)
        {
            if (char.IsLetter(characters[i]))
            {
                if (start) characters[i] = char.ToUpper(characters[i], CultureInfo.InvariantCulture);
                start = false;
            }
            else if (characters[i] is '.' or '!' or '?' && (i + 1 == characters.Length || char.IsWhiteSpace(characters[i + 1])))
                start = true;
        }
        return new string(characters);
    }

    internal static string PlaceName(WeatherLocation location) => string.Join(", ",
        new[] { location.City, location.Region, location.Country }
            .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase));

    private static string Number(double value, string format, string unit)
    {
        var text = value.ToString(format, CultureInfo.InvariantCulture);
        return $"{(text == "-0" ? "0" : text)} {unit}";
    }
}
