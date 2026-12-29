using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace TayOs.Components.Panes.Ski;

/// <summary>
/// Picks the elevation unit. The owner's saved weather units win; without them, the browser locale's region suggests a
/// display default, as in the Weather pane.
/// </summary>
internal static class SkiUnits
{
    private const string DeviceModule = "./_content/TayOs.Panes/weather/device.js";
    private const double FeetPerMetre = 3.28084;
    private const double KilometresPerMile = 1.609344;

    // The United States and its territories use feet.
    private static readonly HashSet<string> FeetRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "US", "AS", "GU", "MP", "PR", "UM", "VI",
    };

    public static SkiElevationUnit ForRegion(string? region) =>
        region is not null && FeetRegions.Contains(region) ? SkiElevationUnit.Feet : SkiElevationUnit.Metres;

    public static SkiElevationUnit Effective(SkiElevationUnit? choice, SkiElevationUnit? localeDefault) =>
        choice ?? localeDefault ?? SkiElevationUnit.Metres;

    /// <summary>Formats an elevation in metres, such as "1,340 m" or "4,396 ft".</summary>
    public static string Format(double metres, SkiElevationUnit unit) => unit == SkiElevationUnit.Feet
        ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(metres * FeetPerMetre):N0} ft")
        : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(metres):N0} m");

    /// <summary>Formats a distance in kilometres, in miles when elevations show in feet, such as "12 km" or "7.5 mi".</summary>
    public static string FormatDistance(double kilometres, SkiElevationUnit unit)
    {
        var (value, suffix) = unit == SkiElevationUnit.Feet ? (kilometres / KilometresPerMile, "mi") : (kilometres, "km");
        return value < 10
            ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(value, 1):0.#} {suffix}")
            : string.Create(CultureInfo.InvariantCulture, $"{Math.Round(value):N0} {suffix}");
    }

    /// <summary>Reads the browser locale's default unit, or null when the browser can't say.</summary>
    internal static async Task<SkiElevationUnit?> ReadLocaleDefaultAsync(IJSRuntime js, ILogger logger, CancellationToken ct)
    {
        try
        {
            await using var module = await js.InvokeAsync<IJSObjectReference>("import", ct, DeviceModule);
            return ForRegion(await module.InvokeAsync<string?>("getRegion", ct));
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException
            or OperationCanceledException or TaskCanceledException)
        {
            logger.LogDebug("Could not read the browser locale ({FailureType}); ski elevations show in metres.", ex.GetType().Name);
            return null;
        }
    }
}
