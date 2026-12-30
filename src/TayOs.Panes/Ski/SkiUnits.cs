using System.Globalization;

namespace TayOs.Components.Panes.Ski;

/// <summary>
/// Picks the elevation unit. The owner's saved weather units win; without them, the browser locale's region suggests a
/// display default, as in the Weather pane.
/// </summary>
internal static class SkiUnits
{
    private const double FeetPerMetre = 3.28084;
    private const double CentimetresPerInch = 2.54;
    private const double MetresPerMile = 1609.344;

    public static SkiElevationUnit Effective(SkiElevationUnit? choice, SkiElevationUnit? localeDefault) =>
        choice ?? localeDefault ?? SkiElevationUnit.Metres;

    /// <summary>Formats an elevation in metres, such as "1,340 m" or "4,396 ft".</summary>
    public static string Format(double metres, SkiElevationUnit unit) => unit == SkiElevationUnit.Feet
        ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(metres * FeetPerMetre):N0} ft")
        : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(metres):N0} m");

    /// <summary>Formats a snow depth in centimetres, such as "224 cm" or "88 in".</summary>
    public static string FormatDepth(double centimetres, SkiElevationUnit unit) => unit == SkiElevationUnit.Feet
        ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(centimetres / CentimetresPerInch):N0} in")
        : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(centimetres):N0} cm");

    /// <summary>Formats a depth change in centimetres with its sign, such as "+12 cm", "−4 in" or "No change".</summary>
    public static string FormatChange(double centimetres, SkiElevationUnit unit)
    {
        var amount = unit == SkiElevationUnit.Feet ? Math.Round(centimetres / CentimetresPerInch) : Math.Round(centimetres);
        if (amount == 0)
            return "No change";
        var sign = amount > 0 ? "+" : "\u2212";
        return string.Create(CultureInfo.InvariantCulture, $"{sign}{Math.Abs(amount):N0} {(unit == SkiElevationUnit.Feet ? "in" : "cm")}");
    }

    /// <summary>Formats a snow water equivalent in millimetres, such as "605 mm" or "23.8 in".</summary>
    public static string FormatWater(double millimetres, SkiElevationUnit unit) => unit == SkiElevationUnit.Feet
        ? string.Create(CultureInfo.InvariantCulture, $"{millimetres / (CentimetresPerInch * 10):N1} in")
        : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(millimetres):N0} mm");

    /// <summary>Formats a distance in metres, such as "4.2 km" or "2.6 mi".</summary>
    public static string FormatDistance(double metres, SkiElevationUnit unit) => unit == SkiElevationUnit.Feet
        ? string.Create(CultureInfo.InvariantCulture, $"{metres / MetresPerMile:N1} mi")
        : string.Create(CultureInfo.InvariantCulture, $"{metres / 1000:N1} km");

    /// <summary>Reads the browser locale's default unit, or null when the browser can't say.</summary>
    internal static async Task<SkiElevationUnit?> ReadLocaleDefaultAsync(IBrowserLocalePreferences locale, CancellationToken ct)
    {
        return await locale.UsesUsCustomaryUnitsAsync(ct) switch
        {
            true => SkiElevationUnit.Feet,
            false => SkiElevationUnit.Metres,
            null => null,
        };
    }
}
