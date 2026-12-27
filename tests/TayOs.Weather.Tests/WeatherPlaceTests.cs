using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.Weather;
using TayOs.Provider.Noaa;
using TayOs.Provider.OpenMeteo;
using Xunit;

namespace TayOs.Weather.Tests;

[Trait("Category", "Unit")]
public sealed class WeatherPlaceTests
{
    [Theory]
    [InlineData(45.52, -122.68, true)]  // Portland, Oregon
    [InlineData(61.22, -149.9, true)]   // Anchorage
    [InlineData(21.31, -157.86, true)]  // Honolulu
    [InlineData(18.47, -66.11, true)]   // San Juan
    [InlineData(13.44, 144.79, true)]   // Hagåtña, Guam
    [InlineData(51.5, -0.12, false)]    // London
    [InlineData(-33.87, 151.21, false)] // Sydney
    [InlineData(19.43, -99.13, false)]  // Mexico City
    public async Task NoaaBindsRadarAndAlertsOnlyInsideItsCoverageWithoutANetworkCall(double latitude, double longitude, bool covered)
    {
        var clients = new NoClients();
        using var services = WeatherTestServices.Build(tayOs => tayOs.AddOpenMeteo().AddNoaa(), clients, TimeProvider.System);

        var place = await WeatherTestServices.PlaceAsync(services, latitude, longitude);

        Assert.NotNull(place.Features.Get<IForecastFeature>());
        Assert.Equal(covered, place.Features.Get<IRadarFeature>() is not null);
        Assert.Equal(covered, place.Features.Get<IAlertFeature>() is not null);
        Assert.Equal(0, clients.Created);
    }

    [Fact]
    public async Task OpenMeteoKeepsItsCreditOnTheForecastFeature()
    {
        using var services = WeatherTestServices.Build(tayOs => tayOs.AddOpenMeteo(), new NoClients(), TimeProvider.System);

        var place = await WeatherTestServices.PlaceAsync(services, 48.85, 2.35);

        Assert.Equal(new WeatherCredit("Open-Meteo.com", "https://open-meteo.com/", "CC BY 4.0",
            "https://creativecommons.org/licenses/by/4.0/"), place.Features.GetRequiredFeature<IForecastFeature>().Credit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProviderDescriptionsReflectTheAvailableWeatherSources(bool allowOpenMeteo)
    {
        var host = new HostApplicationBuilder();
        host.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Weather:AllowNonCommercialOpenMeteo"] = allowOpenMeteo.ToString()
        });
        host.TayOs.AddOpenMeteo().AddNoaa();
        using var services = host.Services.BuildServiceProvider();

        var providers = services.GetServices<IntegrationProvider>().ToArray();
        var forecast = Assert.Single(providers, provider => provider.Capabilities.Contains(typeof(IForecastFeature)));
        Assert.Equal(allowOpenMeteo, forecast.SetupCapabilities.Contains(typeof(IWeatherPlaceSearch)));
        Assert.Equal(!allowOpenMeteo, forecast.Description.Contains("unavailable on this server", StringComparison.Ordinal));
        Assert.Contains(typeof(IWeatherPlaceSearch), forecast.Capabilities);
        var alerts = Assert.Single(providers, provider => provider.Capabilities.Contains(typeof(IAlertFeature)));
        Assert.Contains(typeof(IRadarFeature), alerts.Capabilities);
        Assert.Contains("US places", alerts.Description);
    }

    [Fact]
    public async Task ALaterLinkCanWrapTheForecastAndRemoveRadar()
    {
        using var services = WeatherTestServices.Build(tayOs => tayOs.AddOpenMeteo().AddNoaa()
            .AddFeatureProvider<IWeatherPlaceFeatureContext, OverrideLink>(order: 200), new NoClients(), TimeProvider.System);

        var place = await WeatherTestServices.PlaceAsync(services, 45.52, -122.68);

        var forecast = Assert.IsType<OverrideLink.Branded>(place.Features.Get<IForecastFeature>());
        Assert.Equal("Open-Meteo.com", forecast.Inner.Credit.Source);
        Assert.Equal("Example", forecast.Credit.Source);
        Assert.Null(place.Features.Get<IRadarFeature>());
        Assert.NotNull(place.Features.Get<IAlertFeature>());
    }

    [Fact]
    public async Task TheUsersPlacesLoadOnFirstReadAreKeyedByIdAndRebuildWhenTheyChange()
    {
        var oregon = new WeatherLocation(1, "Portland", "Oregon", "United States", 45.52, -122.68);
        var paris = new WeatherLocation(2, "Paris", null, "France", 48.85, 2.35);
        var places = new FakePlaces([new(oregon, "Home", true)]);
        var owner = new WeatherTestUser();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        WeatherTestUser.Register(builder.TayOs, places, owner);
        builder.TayOs.AddWeather().AddOpenMeteo().AddNoaa()
            .AddFeatureProvider<IWeatherPlaceFeatureContext, TrackLifetime>();
        builder.Services.AddLogging().AddSingleton<IHttpClientFactory>(new NoClients());
        using var root = builder.Services.BuildServiceProvider();
        var user = await WeatherTestUser.OpenAsync(root);

        Assert.Equal(0, places.Reads);
        var home = Assert.Single(await user.WeatherPlaces.ListAsync(default));
        Assert.Equal((1L, "Home"), (home.Id, home.Name));
        Assert.Same(home, user.Features.GetKeyed<IWeatherPlace>("1"));
        Assert.NotNull(home.Features.Get<IRadarFeature>());
        var homeResource = home.Features.GetRequiredFeature<PlaceResource>();

        places.Places = [new(oregon, null, false), new(paris, null, true)];
        Assert.Same(home, Assert.Single(await user.WeatherPlaces.ListAsync(default)));
        Assert.Null(await user.WeatherPlaces.GetAsync(2, default));
        Assert.Equal(1, places.Reads);
        Assert.False(homeResource.Disposed);

        owner.PlacesChanged();
        Assert.True(home.ChangeToken.HasChanged);
        var rebuilt = await user.WeatherPlaces.GetAsync(2, default);
        Assert.Equal(("Paris", false), (rebuilt!.Name, rebuilt.Features.Get<IRadarFeature>() is not null));
        Assert.Equal([1L, 2L], (await user.WeatherPlaces.ListAsync(default)).Select(place => place.Id));
        Assert.Equal("Portland", user.Features.GetKeyed<IWeatherPlace>("1")!.Name);
        Assert.Equal(2, places.Reads);
        Assert.True(homeResource.Disposed);
        var rebuiltResource = rebuilt.Features.GetRequiredFeature<PlaceResource>();
        Assert.False(rebuiltResource.Disposed);

        await user.DisposeAsync();
        Assert.True(rebuiltResource.Disposed);
    }

    private sealed class TrackLifetime : IFeatureProvider<IWeatherPlaceFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var resource = new PlaceResource();
            context.RegisterForDispose(resource);
            context.Host.Features.Set(resource);
            return next();
        }
    }

    private sealed class PlaceResource : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OverrideLink : IFeatureProvider<IWeatherPlaceFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var features = context.Host.Features;
            if (features.Get<IForecastFeature>() is { } forecast)
                features.Set<IForecastFeature>(new Branded(forecast));
            features.Set<IRadarFeature>(null);
            return next();
        }

        internal sealed class Branded(IForecastFeature inner) : IForecastFeature
        {
            public IForecastFeature Inner => inner;
            public WeatherCredit Credit { get; } = new("Example", "https://example.com/", "CC0", "https://example.com/licence");
            public Task<WeatherReport> ReadWeatherAsync(CancellationToken ct) => inner.ReadWeatherAsync(ct);
        }
    }

    /// <summary>Counts clients created, so binding can be shown to make no network call.</summary>
    private sealed class NoClients : IHttpClientFactory
    {
        public int Created { get; private set; }

        public HttpClient CreateClient(string name)
        {
            Created++;
            throw new InvalidOperationException("Binding must not use the network.");
        }
    }
}
