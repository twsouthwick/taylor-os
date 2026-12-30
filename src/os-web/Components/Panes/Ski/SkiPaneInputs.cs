using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Components.Panes.Traffic;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using TayOs.Mountains;
using TayOs.Services;
using TayOs.Traffic;
using Module = TayOs.Weather;

namespace TayOs.Components.Panes.Ski;

internal static class SkiPaneInputs
{
    /// <summary>
    /// Adds the Ski resorts Settings tab and the Ski pane when the Mountains module is registered, with nearby traffic
    /// cameras on resort cards when the Traffic module is registered too.
    /// </summary>
    internal static IServiceCollection AddSkiPaneInputs(this IServiceCollection services)
    {
        var module = typeof(MountainsModule).Assembly;
        if (!services.Any(service => service.ServiceType.Assembly == module))
            return services;
        services.AddBrowserLocalePreferences();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionGroup, SkiConnections>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISkiResortCardRegion, SnowRegion>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISkiResortCardRegion, SkiSnowDepthCardRegion>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISkiResortCardRegion, SkiSnowDepthSetupCardRegion>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISkiResortCardRegion, PassRegion>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISkiResortCardRegion, AvalancheDangerRegion>());
        var traffic = typeof(TrafficModule).Assembly;
        if (services.Any(service => service.ServiceType.Assembly == traffic))
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ISkiResortCardRegion>(
                new SkiNearbyCamerasRegion(ConnectionRoutes.Add(TrafficCamerasSection.SectionId))));
        return services.AddSettingsSection<SkiResortsSection>().AddPaneView<SkiPaneView>();
    }

    private sealed class SnowRegion() : SkiResortCardRegion<ISnowForecastFeature, SnowForecastRegion>("snow-forecast");
    private sealed class PassRegion() : SkiResortCardRegion<IPassConditionsFeature, PassConditionsRegion>("pass-conditions");

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            SkiPaneSource.Attach(context.Host, context.Services);
        }
    }
}

/// <summary>
/// Adapts the user's saved resorts, Core place search and the owner's weather units to the Ski resorts Settings tab and the
/// Ski pane. Resorts store only the chosen place's name, coordinates and elevation; the search provider isn't kept.
/// </summary>
internal sealed class SkiPaneSource(ITayOsUser owner, Module.IWeatherPlaceSearch? search) : ISkiSettingsInputs, ISkiPaneInputs
{
    internal static void Attach(ITayOsUser user, IServiceProvider services)
    {
        if (user.Features.Get<ISkiResorts>() is null)
            return;
        var source = new SkiPaneSource(user, services.GetService<Module.IWeatherPlaceSearch>());
        user.Features.Set<ISkiSettingsInputs>(source);
        user.Features.Set<ISkiPaneInputs>(source);
    }

    private Module.IWeatherPlaces? WeatherPreferences => owner.Features.Get<Module.IWeatherPlaces>();

    // Resort features follow the owner's provider choices, such as turning on a snow depth provider.
    public IReadOnlyList<ChangeTopic> ReloadTopics => WeatherPreferences is null
        ? [IUserProviders.Changed]
        : [IUserProviders.Changed, WeatherPaneView.PreferencesChanged];

    Task<IReadOnlyList<SavedSkiResort>> ISkiSettingsInputs.ListAsync(CancellationToken ct) => owner.SavedSkiResorts.ListAsync(ct);

    Task<IReadOnlyList<ISkiResort>> ISkiPaneInputs.ListAsync(CancellationToken ct) => owner.SkiResorts.ListAsync(ct);

    public async Task<SkiElevationUnit?> ReadUnitAsync(CancellationToken ct) =>
        WeatherPreferences is { } preferences ? await preferences.ReadUnitAsync(ct) switch
        {
            Module.TemperatureUnit.Fahrenheit => SkiElevationUnit.Feet,
            Module.TemperatureUnit.Celsius => SkiElevationUnit.Metres,
            _ => null,
        } : null;

    public async Task<SkiPlaceSearchStatus> ReadSearchAsync(CancellationToken ct)
    {
        if (search is null)
            return SkiPlaceSearchStatus.Unregistered;
        var choice = (await owner.Providers.ListAsync(ct))
            .FirstOrDefault(choice => choice.Provider.SetupCapabilities.Contains(typeof(Module.IWeatherPlaceSearch)));
        return choice is null ? SkiPlaceSearchStatus.Unregistered : new(choice.Provider.DisplayName, choice.Enabled);
    }

    public async Task<IReadOnlyList<SkiPlaceResult>> SearchAsync(string query, CancellationToken ct)
    {
        if (search is null)
            throw new SkiPlaceSearchUnavailableException();
        try
        {
            return [.. (await search.SearchAsync(owner, query, ct)).Select(location => new SkiPlaceResult(location.Id, location.City,
                string.Join(", ", new[] { location.Region, location.Country }.Where(part => !string.IsNullOrWhiteSpace(part))),
                location.Latitude, location.Longitude, location.Elevation))];
        }
        catch (Module.WeatherUnavailableException)
        {
            throw new SkiPlaceSearchUnavailableException();
        }
    }

    public Task<(AddSkiResortResult Outcome, long? Id)> AddAsync(NewSkiResort resort, CancellationToken ct) =>
        owner.SavedSkiResorts.AddAsync(resort, ct);

    public Task<bool> RenameAsync(long id, string name, CancellationToken ct) => owner.SavedSkiResorts.RenameAsync(id, name, ct);

    public Task<bool> RemoveAsync(long id, CancellationToken ct) => owner.SavedSkiResorts.RemoveAsync(id, ct);
}
