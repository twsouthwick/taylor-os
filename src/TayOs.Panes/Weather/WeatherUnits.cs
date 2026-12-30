namespace TayOs.Components.Panes.Weather;

/// <summary>
/// Picks the units to show. The owner's saved choice wins; without one, the browser locale's region suggests a display
/// default that isn't saved.
/// </summary>
internal static class WeatherUnits
{
    /// <summary>The owner's choice, or the locale default when they haven't chosen.</summary>
    public static TemperatureUnit Effective(TemperatureUnit? choice, TemperatureUnit? localeDefault) =>
        choice ?? localeDefault ?? TemperatureUnit.Celsius;

    /// <summary>Reads the browser locale's default units, or null when the browser can't say.</summary>
    internal static async Task<TemperatureUnit?> ReadLocaleDefaultAsync(IBrowserLocalePreferences locale, CancellationToken ct)
    {
        return await locale.UsesUsCustomaryUnitsAsync(ct) switch
        {
            true => TemperatureUnit.Fahrenheit,
            false => TemperatureUnit.Celsius,
            null => null,
        };
    }
}
