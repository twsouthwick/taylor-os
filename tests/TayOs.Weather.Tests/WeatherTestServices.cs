using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Weather.Tests;

/// <summary>Builds providers through their public registrations, with fake HTTP clients and time.</summary>
internal static class WeatherTestServices
{
    public static TestWeather Resolve(Func<ITayOsBuilder, ITayOsBuilder> add, IHttpClientFactory clients, TimeProvider clock) =>
        new(Build(add, clients, clock));

    public static ServiceProvider Build(Func<ITayOsBuilder, ITayOsBuilder> add, IHttpClientFactory clients, TimeProvider clock)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration["Weather:AllowNonCommercialOpenMeteo"] = "true";
        add(builder.TayOs.AddWeather());
        builder.Services.AddLogging().AddSingleton(clients).AddSingleton(clock);
        return builder.Services.BuildServiceProvider();
    }

    /// <summary>Builds a saved place at the coordinates through the registered <see cref="IWeatherPlaceFeatureContext"/> links.</summary>
    public static async Task<IWeatherPlace> PlaceAsync(IServiceProvider services, double latitude, double longitude, long id = 1)
    {
        var scope = services.CreateScope().ServiceProvider;
        var place = new TestPlace(id, $"Place {id}", latitude, longitude, new FeatureCollection(), NullChangeToken.Singleton);
        await scope.GetRequiredService<IFeatureChain<IWeatherPlaceFeatureContext>>().AddFeaturesAsync(new TestContext(place, scope, new TestUser()), default);
        return place;
    }

    private sealed record TestPlace(long Id, string Name, double Latitude, double Longitude, IFeatureCollection Features,
        IChangeToken ChangeToken) : IWeatherPlace;

    private sealed record TestContext(IWeatherPlace Host, IServiceProvider Services, ITayOsUser User) : IWeatherPlaceFeatureContext
    {
        public Guid OwnerId => User.Id;
    }

    internal sealed class TestUser : ITayOsUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection { [typeof(IUserProviders)] = new WeatherChoices() };
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    internal sealed class WeatherChoices : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }
}

/// <summary>Reads each provider's features from a place built at the requested coordinates.</summary>
internal sealed class TestWeather(IServiceProvider services)
{
    public Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct) =>
        services.GetRequiredService<IWeatherPlaceSearch>().SearchAsync(new WeatherTestServices.TestUser(), query, ct);

    public async Task<WeatherReport> ReadWeatherAsync(double latitude, double longitude, CancellationToken ct) =>
        await (await Feature<IForecastFeature>(latitude, longitude)).ReadWeatherAsync(ct);

    public async Task<RadarReport> ReadRadarAsync(double latitude, double longitude, CancellationToken ct) =>
        await (await Feature<IRadarFeature>(latitude, longitude)).ReadRadarAsync(ct);

    public async Task<AlertReport> ReadAlertsAsync(double latitude, double longitude, CancellationToken ct) =>
        await (await Feature<IAlertFeature>(latitude, longitude)).ReadAlertsAsync(ct);

    private async Task<T> Feature<T>(double latitude, double longitude) where T : notnull =>
        (await WeatherTestServices.PlaceAsync(services, latitude, longitude)).Features.GetRequiredFeature<T>();
}
