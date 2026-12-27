using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace TayOs.Components.Panes.Weather;

/// <summary>
/// Picks the units to show. The owner's saved choice wins; without one, the browser locale's region suggests a display
/// default that isn't saved.
/// </summary>
internal static class WeatherUnits
{
    internal const string DeviceModule = "./_content/TayOs.Panes/weather/device.js";

    // The United States and its territories use °F, mph and inches.
    private static readonly HashSet<string> FahrenheitRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "US", "AS", "GU", "MP", "PR", "UM", "VI",
    };

    /// <summary>The display default for a locale region such as "US", metric when the region is unknown.</summary>
    public static TemperatureUnit ForRegion(string? region) =>
        region is not null && FahrenheitRegions.Contains(region) ? TemperatureUnit.Fahrenheit : TemperatureUnit.Celsius;

    /// <summary>The owner's choice, or the locale default when they haven't chosen.</summary>
    public static TemperatureUnit Effective(TemperatureUnit? choice, TemperatureUnit? localeDefault) =>
        choice ?? localeDefault ?? TemperatureUnit.Celsius;

    /// <summary>Reads the browser locale's default units, or null when the browser can't say.</summary>
    internal static async Task<TemperatureUnit?> ReadLocaleDefaultAsync(IJSRuntime js, ILogger logger, CancellationToken ct)
    {
        try
        {
            await using var module = await js.InvokeAsync<IJSObjectReference>("import", ct, DeviceModule);
            return ForRegion(await module.InvokeAsync<string?>("getRegion", ct));
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException
            or OperationCanceledException or TaskCanceledException)
        {
            logger.LogDebug("Could not read the browser locale ({FailureType}); weather shows metric units.", ex.GetType().Name);
            return null;
        }
    }
}
