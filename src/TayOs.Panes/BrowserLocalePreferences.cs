using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace TayOs.Components.Panes;

public interface IBrowserLocalePreferences
{
    /// <summary>Returns the locale's customary-unit preference, or null if it could not be read.</summary>
    Task<bool?> UsesUsCustomaryUnitsAsync(CancellationToken ct);
}

public static class BrowserLocalePreferencesExtensions
{
    public static IServiceCollection AddBrowserLocalePreferences(this IServiceCollection services)
    {
        services.TryAddScoped<IBrowserLocalePreferences, BrowserLocalePreferences>();
        return services;
    }
}

internal sealed class BrowserLocalePreferences(IJSRuntime js, ILogger<BrowserLocalePreferences> logger)
    : IBrowserLocalePreferences
{
    internal const string DeviceModule = "./_content/TayOs.Panes/weather/device.js";

    private static readonly HashSet<string> CustomaryRegions = new(StringComparer.OrdinalIgnoreCase)
    {
        "US", "AS", "GU", "MP", "PR", "UM", "VI",
    };

    public async Task<bool?> UsesUsCustomaryUnitsAsync(CancellationToken ct)
    {
        try
        {
            await using var module = await js.InvokeAsync<IJSObjectReference>("import", ct, DeviceModule);
            var region = await module.InvokeAsync<string?>("getRegion", ct);
            return region is not null && CustomaryRegions.Contains(region);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            logger.LogDebug("Could not read the browser locale ({FailureType}); the locale unit preference is unavailable.", ex.GetType().Name);
            return null;
        }
    }
}
