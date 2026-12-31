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
        // Arrange
        var clients = new NoClients();
        using var services = WeatherTestServices.Build(tayOs => tayOs.AddOpenMeteo().AddNoaa(), clients, TimeProvider.System);

        // Act
        var place = await WeatherTestServices.PlaceAsync(services, latitude, longitude);

        // Assert
        Assert.NotNull(place.Features.Get<IForecastFeature>());
        Assert.Equal(covered, place.Features.Get<IRadarFeature>() is not null);
        Assert.Equal(covered, place.Features.Get<IAlertFeature>() is not null);
        Assert.Equal(0, clients.Created);
    }

    [Fact]
    public async Task OpenMeteoKeepsItsCreditOnTheForecastFeature()
    {
        // Arrange
        using var services = WeatherTestServices.Build(tayOs => tayOs.AddOpenMeteo(), new NoClients(), TimeProvider.System);

        // Act
        var place = await WeatherTestServices.PlaceAsync(services, 48.85, 2.35);

        // Assert
        Assert.Equal(new WeatherCredit("Open-Meteo.com", "https://open-meteo.com/", "CC BY 4.0",
            "https://creativecommons.org/licenses/by/4.0/"), place.Features.GetRequiredFeature<IForecastFeature>().Credit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProviderDescriptionsReflectTheAvailableWeatherSources(bool allowOpenMeteo)
    {
        // Arrange
        var host = new HostApplicationBuilder();
        host.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Weather:AllowNonCommercialOpenMeteo"] = allowOpenMeteo.ToString()
        });
        host.TayOs.AddOpenMeteo().AddNoaa();
        using var services = host.Services.BuildServiceProvider();

        // Act
        var providers = services.GetServices<IntegrationProvider>().ToArray();

        // Assert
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
        // Arrange
        using var services = WeatherTestServices.Build(tayOs => tayOs.AddOpenMeteo().AddNoaa()
            .AddFeatureProvider<IWeatherPlaceFeatureContext, OverrideLink>(order: 200), new NoClients(), TimeProvider.System);

        // Act
        var place = await WeatherTestServices.PlaceAsync(services, 45.52, -122.68);

        // Assert
        var forecast = Assert.IsType<OverrideLink.Branded>(place.Features.Get<IForecastFeature>());
        Assert.Equal("Open-Meteo.com", forecast.Inner.Credit.Source);
        Assert.Equal("Example", forecast.Credit.Source);
        Assert.Null(place.Features.Get<IRadarFeature>());
        Assert.NotNull(place.Features.Get<IAlertFeature>());
    }

    [Fact]
    public async Task OpeningTheUserDoesNotReadItsPlaces()
    {
        // Arrange
        await using var places = new UserPlaces();

        // Act
        await places.OpenAsync();

        // Assert
        Assert.Equal(0, places.Store.Reads);
    }

    [Fact]
    public async Task TheUsersPlacesLoadOnFirstReadAndAreKeyedById()
    {
        // Arrange
        await using var places = new UserPlaces();
        var user = await places.OpenAsync();

        // Act
        var listed = await user.WeatherPlaces.ListAsync(default);

        // Assert
        var home = Assert.Single(listed);
        Assert.Equal((1L, "Home"), (home.Id, home.Name));
        Assert.Same(home, user.Features.GetKeyed<IWeatherPlace>("1"));
        Assert.NotNull(home.Features.Get<IRadarFeature>());
        Assert.Equal(1, places.Store.Reads);
    }

    [Fact]
    public async Task ListingAgainBeforeAChangeKeepsTheLoadedPlaces()
    {
        // Arrange
        await using var places = new UserPlaces();
        var user = await places.OpenAsync();
        var home = Assert.Single(await user.WeatherPlaces.ListAsync(default));
        places.Store.Places = [new(UserPlaces.Oregon, null, false), new(UserPlaces.Paris, null, true)];

        // Act
        var listed = await user.WeatherPlaces.ListAsync(default);

        // Assert
        Assert.Same(home, Assert.Single(listed));
        Assert.Equal(1, places.Store.Reads);
        Assert.False(home.Features.GetRequiredFeature<PlaceResource>().Disposed);
    }

    [Fact]
    public async Task APlaceAddedToTheStoreIsNotFoundBeforeAChange()
    {
        // Arrange
        await using var places = new UserPlaces();
        var user = await places.OpenAsync();
        await user.WeatherPlaces.ListAsync(default);
        places.Store.Places = [new(UserPlaces.Oregon, null, false), new(UserPlaces.Paris, null, true)];

        // Act
        var paris = await user.WeatherPlaces.GetAsync(2, default);

        // Assert
        Assert.Null(paris);
        Assert.Equal(1, places.Store.Reads);
    }

    [Fact]
    public async Task APlacesChangeExpiresTheLoadedPlaces()
    {
        // Arrange
        await using var places = new UserPlaces();
        var user = await places.OpenAsync();
        var home = Assert.Single(await user.WeatherPlaces.ListAsync(default));

        // Act
        places.Owner.PlacesChanged();

        // Assert
        Assert.True(home.ChangeToken.HasChanged);
    }

    [Fact]
    public async Task TheFirstReadAfterAChangeRebuildsThePlacesAndReleasesTheOldOnes()
    {
        // Arrange
        await using var places = new UserPlaces();
        var user = await places.OpenAsync();
        var home = Assert.Single(await user.WeatherPlaces.ListAsync(default));
        places.Store.Places = [new(UserPlaces.Oregon, null, false), new(UserPlaces.Paris, null, true)];
        places.Owner.PlacesChanged();

        // Act
        var rebuilt = await user.WeatherPlaces.GetAsync(2, default);

        // Assert
        Assert.Equal(("Paris", false), (rebuilt!.Name, rebuilt.Features.Get<IRadarFeature>() is not null));
        Assert.Equal(2, places.Store.Reads);
        Assert.True(home.Features.GetRequiredFeature<PlaceResource>().Disposed);
        Assert.False(rebuilt.Features.GetRequiredFeature<PlaceResource>().Disposed);
    }

    [Fact]
    public async Task ListingAfterAChangeReturnsAndKeysTheRebuiltPlaces()
    {
        // Arrange
        await using var places = new UserPlaces();
        var user = await places.OpenAsync();
        await user.WeatherPlaces.ListAsync(default);
        places.Store.Places = [new(UserPlaces.Oregon, null, false), new(UserPlaces.Paris, null, true)];
        places.Owner.PlacesChanged();

        // Act
        var listed = await user.WeatherPlaces.ListAsync(default);

        // Assert
        Assert.Equal([1L, 2L], listed.Select(place => place.Id));
        Assert.Equal("Portland", user.Features.GetKeyed<IWeatherPlace>("1")!.Name);
        Assert.Equal(2, places.Store.Reads);
    }

    [Fact]
    public async Task DisposingTheUserReleasesItsPlaces()
    {
        // Arrange
        await using var places = new UserPlaces();
        var user = await places.OpenAsync();
        var home = Assert.Single(await user.WeatherPlaces.ListAsync(default));

        // Act
        await user.DisposeAsync();

        // Assert
        Assert.True(home.Features.GetRequiredFeature<PlaceResource>().Disposed);
    }

    /// <summary>A user whose saved places start as a default Portland home, with a resource tracked per bound place.</summary>
    private sealed class UserPlaces : IAsyncDisposable
    {
        public static readonly WeatherLocation Oregon = new(1, "Portland", "Oregon", "United States", 45.52, -122.68);
        public static readonly WeatherLocation Paris = new(2, "Paris", null, "France", 48.85, 2.35);

        private readonly ServiceProvider _root;
        private WeatherTestUser.OpenedUser? _user;

        public UserPlaces()
        {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            WeatherTestUser.Register(builder.TayOs, Store, Owner);
            builder.TayOs.AddWeather().AddOpenMeteo().AddNoaa()
                .AddFeatureProvider<IWeatherPlaceFeatureContext, TrackLifetime>();
            builder.Services.AddLogging().AddSingleton<IHttpClientFactory>(new NoClients());
            _root = builder.Services.BuildServiceProvider();
        }

        public FakePlaces Store { get; } = new([new(Oregon, "Home", true)]);
        public WeatherTestUser Owner { get; } = new();

        public async Task<WeatherTestUser.OpenedUser> OpenAsync() => _user = await WeatherTestUser.OpenAsync(_root);

        public async ValueTask DisposeAsync()
        {
            if (_user is not null)
                await _user.DisposeAsync();
            await _root.DisposeAsync();
        }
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
