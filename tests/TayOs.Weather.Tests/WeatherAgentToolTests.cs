using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Plugins;
using TayOs.Provider.OpenMeteo;
using TayOs.Services;
using TayOs.Services.Weather;
using Xunit;

namespace TayOs.Weather.Tests;

[Trait("Category", "Unit")]
public sealed class WeatherAgentToolTests
{
    private const string ForecastTool = "tayos.weather.forecast";
    private const string AlertTool = "tayos.weather.alerts";
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
    private static readonly WeatherLocation Seattle = new(1, "Seattle", "Washington", "United States", 47.6, -122.3);
    private static readonly WeatherLocation Paris = new(2, "Paris", null, "France", 48.85, 2.35);
    private static readonly IntegrationProvider Forecasts = new("forecasts", "Forecasts") { Capabilities = [typeof(IForecastFeature)] };
    private static readonly IntegrationProvider Alerts = new("alerts", "Alerts") { Capabilities = [typeof(IAlertFeature)] };

    [Theory]
    [InlineData(ForecastTool)]
    [InlineData(AlertTool)]
    public async Task EachWeatherToolReadsBriefings(string id)
    {
        // Arrange
        await using var weather = await WeatherAsync(new FakeReads());

        // Act
        var tool = weather.Tool(id);

        // Assert
        Assert.True(tool.HasBriefingReader);
    }

    [Theory]
    [InlineData(ForecastTool, "Weather forecast")]
    [InlineData(AlertTool, "Weather alerts")]
    public async Task EachWeatherToolScopeHasItsLabel(string id, string label)
    {
        // Arrange
        await using var weather = await WeatherAsync(new FakeReads());

        // Act
        var scope = weather.Scope(id);

        // Assert
        Assert.Equal(label, scope.ToolLabel);
    }

    [Fact]
    public async Task ForecastChoicesListEveryPlaceWithAForecast()
    {
        // Arrange
        await using var weather = await WeatherAsync(new FakeReads());

        // Act
        var options = await weather.Scope(ForecastTool).ListAsync(default);

        // Assert
        Assert.Equal(new AgentToolScopeOption[] { new("1", "Home"), new("2", "Paris") }, options);
    }

    [Fact]
    public async Task AlertChoicesDisablePlacesOutsideAlertCoverage()
    {
        // Arrange
        // Only Seattle is inside the fake alert provider's coverage.
        await using var weather = await WeatherAsync(new FakeReads());

        // Act
        var options = await weather.Scope(AlertTool).ListAsync(default);

        // Assert
        Assert.Equal(new AgentToolScopeOption[] { new("1", "Home"), new("2", "Paris", Disabled: true) }, options);
    }

    [Fact]
    public async Task APlaceOutsideAlertCoverageDoesNotResolveForAlerts()
    {
        // Arrange
        await using var weather = await WeatherAsync(new FakeReads());

        // Act
        var grant = await weather.ResolveAsync(AlertTool, "2");

        // Assert
        Assert.Null(grant);
    }

    [Fact]
    public async Task ForecastReadsOnlyTheBoundPlaceInTheOwnersUnitWithAttribution()
    {
        // Arrange
        var reads = ForecastReads();
        await using var weather = await WeatherAsync(reads, TemperatureUnit.Fahrenheit);
        var grant = await weather.ResolveAsync(ForecastTool, "2");

        // Act
        var result = await weather.Tool(ForecastTool).ReadAsync(weather.Handlers, weather.User, grant!.Resource,
            JsonSerializer.SerializeToElement(new { days = 2 }), default);

        // Assert
        Assert.Equal(new[] { Paris.Id }, reads.Places);
        Assert.Equal("Paris", result.GetProperty("place").GetString());
        Assert.Equal("available", result.GetProperty("status").GetString());
        Assert.Equal(Now, result.GetProperty("retrievedAt").GetDateTimeOffset());
        Assert.Equal("°F", result.GetProperty("units").GetProperty("temperature").GetString());
        Assert.Equal(50, result.GetProperty("current").GetProperty("temperature").GetDouble());
        Assert.Equal(0.1, result.GetProperty("current").GetProperty("precipitation").GetDouble());
        Assert.Equal("rain", result.GetProperty("current").GetProperty("condition").GetString());
        var days = result.GetProperty("days").EnumerateArray().ToArray();
        Assert.Equal(2, days.Length);
        Assert.Equal(10, days[0].GetProperty("windSpeed").GetDouble());
        Assert.Equal("Weather data by Example Weather", result.GetProperty("attribution").GetProperty("text").GetString());
        Assert.Equal("https://weather.example.com/", result.GetProperty("attribution").GetProperty("link").GetString());
        Assert.Equal("CC BY 4.0", result.GetProperty("attribution").GetProperty("licence").GetString());
        Assert.Equal("https://creativecommons.org/licenses/by/4.0/",
            result.GetProperty("attribution").GetProperty("licenceLink").GetString());
    }

    [Theory]
    [InlineData("""{"days":8}""")]
    [InlineData("""{"placeId":1}""")]
    public async Task ForecastArgumentsOutsideTheToolContractAreRejected(string arguments)
    {
        // Arrange
        await using var weather = await WeatherAsync(ForecastReads());
        var grant = await weather.ResolveAsync(ForecastTool, "2");

        // Act & Assert
        await Assert.ThrowsAsync<AgentToolContractException>(() => weather.Tool(ForecastTool).ReadAsync(weather.Handlers,
            weather.User, grant!.Resource, JsonSerializer.Deserialize<JsonElement>(arguments), default));
    }

    [Fact]
    public async Task TheForecastBriefingNamesThePlaceAndCreditsTheSource()
    {
        // Arrange
        await using var weather = await WeatherAsync(ForecastReads(), TemperatureUnit.Fahrenheit);
        var grant = await weather.ResolveAsync(ForecastTool, "2");

        // Act
        var briefings = await weather.Tool(ForecastTool).ReadBriefingAsync(weather.Handlers, weather.User, grant!.Resource, default);

        // Assert
        var briefing = Assert.Single(briefings);
        Assert.Equal("Forecast for Paris", briefing.Excerpt.Title);
        Assert.Equal("https://weather.example.com/", briefing.Link);
        Assert.Contains("licensed under CC BY 4.0 (https://creativecommons.org/licenses/by/4.0/)", briefing.Excerpt.Excerpt);
    }

    [Fact]
    public async Task LongProviderTextIsBoundedWithoutDroppingAlertDetails()
    {
        // Arrange
        await using var weather = await WeatherAsync(LongAlertReads());
        var grant = await weather.ResolveAsync(AlertTool, "1");

        // Act
        var result = await weather.Tool(AlertTool).ReadAsync(weather.Handlers, weather.User, grant!.Resource,
            JsonSerializer.SerializeToElement(new { }), default);

        // Assert
        Assert.Equal(159, result.GetProperty("alerts")[0].GetProperty("event").GetString()!.Length);
        Assert.Equal(399, result.GetProperty("alerts")[0].GetProperty("headline").GetString()!.Length);
    }

    [Fact]
    public async Task ALongAlertBriefingKeepsTheSeverityExpiryAndIssuerBeforeTheHeadline()
    {
        // Arrange
        await using var weather = await WeatherAsync(LongAlertReads());
        var grant = await weather.ResolveAsync(AlertTool, "1");

        // Act
        var briefings = await weather.Tool(AlertTool).ReadBriefingAsync(weather.Handlers, weather.User, grant!.Resource, default);

        // Assert
        Assert.StartsWith("Severity: severe. Until 2026-12-21 20:00 UTC. Issued by NWS Seattle WA. hhh",
            Assert.Single(briefings).Excerpt.Excerpt);
    }

    [Fact]
    public async Task APlaceWithoutAServableForecastIsNotSelectable()
    {
        // Arrange
        await using var weather = await NonCommercialForecastAsync();

        // Act
        var options = await weather.Scope(ForecastTool).ListAsync(default);

        // Assert
        Assert.True(Assert.Single(options).Disabled);
    }

    [Fact]
    public async Task APlaceWithoutAServableForecastDoesNotResolve()
    {
        // Arrange
        await using var weather = await NonCommercialForecastAsync();

        // Act
        var grant = await weather.ResolveAsync(ForecastTool, "1");

        // Assert
        Assert.Null(grant);
    }

    [Theory]
    [InlineData("active", "Winter Storm Warning")]
    [InlineData("none-active", null)]
    [InlineData("not-covered", null)]
    [InlineData("unavailable", null)]
    public async Task AlertsDistinguishActiveNoneActiveNotCoveredAndUnavailable(string status, string? alert)
    {
        // Arrange
        await using var weather = await WeatherAsync(AlertReads(status));
        var grant = await weather.ResolveAsync(AlertTool, "1");

        // Act
        var result = await weather.Tool(AlertTool).ReadAsync(weather.Handlers, weather.User, grant!.Resource,
            JsonSerializer.SerializeToElement(new { }), default);

        // Assert
        Assert.Equal(status, result.GetProperty("status").GetString());
        Assert.Equal(alert is null ? Array.Empty<string?>() : [alert], result.GetProperty("alerts").EnumerateArray()
            .Select(item => item.GetProperty("event").GetString()));
        if (alert is not null)
        {
            var issuer = result.GetProperty("alerts")[0].GetProperty("issuer");
            Assert.Equal("NWS Seattle WA", issuer.GetProperty("text").GetString());
            Assert.Equal("https://alerts.example.gov/seattle", issuer.GetProperty("link").GetString());
        }
    }

    [Theory]
    [InlineData("active")]
    [InlineData("none-active")]
    [InlineData("not-covered")]
    [InlineData("unavailable")]
    public async Task EveryAlertStatusBriefsUnderThePlaceName(string status)
    {
        // Arrange
        await using var weather = await WeatherAsync(AlertReads(status));
        var grant = await weather.ResolveAsync(AlertTool, "1");

        // Act
        var briefing = await weather.Tool(AlertTool).ReadBriefingAsync(weather.Handlers, weather.User, grant!.Resource, default);

        // Assert
        Assert.NotEmpty(briefing);
        Assert.All(briefing, item => Assert.Contains("Home", item.Excerpt.Title));
    }

    [Fact]
    public async Task TheOwnersPlaceResolvesAtItsCurrentRevision()
    {
        // Arrange
        await using var weather = await WeatherAsync(new FakeReads());

        // Act
        var grant = await weather.ResolveAsync(ForecastTool, "1");

        // Assert
        Assert.Equal(weather.Places.Places[0].Revision, grant?.Revision);
    }

    [Theory]
    [InlineData(true, "1")]
    [InlineData(false, "01")]
    [InlineData(false, "3")]
    public async Task ResolutionFailsClosedForOtherOwnersAndUnknownPlaces(bool otherOwner, string value)
    {
        // Arrange
        await using var weather = await WeatherAsync(new FakeReads());
        var owner = otherOwner ? Guid.NewGuid() : weather.User.Id;

        // Act
        var grant = await weather.Scope(ForecastTool).ResolveResourceAsync(owner, value, default);

        // Assert
        Assert.Null(grant);
    }

    [Theory]
    [InlineData(ForecastTool)]
    [InlineData(AlertTool)]
    public async Task TurningTheProvidersOffStopsResolvingTheirSources(string id)
    {
        // Arrange
        await using var weather = await WeatherAsync(new FakeReads());
        weather.Providers.Enabled = false;

        // Act
        var grant = await weather.ResolveAsync(id, "1");

        // Assert
        Assert.Null(grant);
    }

    [Fact]
    public async Task TurningTheProvidersOffDisablesEveryForecastChoice()
    {
        // Arrange
        await using var weather = await WeatherAsync(new FakeReads());
        weather.Providers.Enabled = false;

        // Act
        var options = await weather.Scope(ForecastTool).ListAsync(default);

        // Assert
        Assert.All(options, option => Assert.True(option.Disabled));
    }

    [Theory]
    [InlineData(ForecastTool)]
    [InlineData(AlertTool)]
    public async Task ReadsFailClosedWhenTheBoundPlacesProviderIsTurnedOff(string id)
    {
        // Arrange
        var reads = new FakeReads();
        await using var weather = await WeatherAsync(reads);
        var resource = (await weather.ResolveAsync(id, "1"))!.Resource;
        reads.Disabled = true;

        // Act
        await Assert.ThrowsAsync<AgentToolAccessException>(() => weather.Tool(id).ReadAsync(weather.Handlers,
            weather.User, resource, JsonSerializer.SerializeToElement(new { }), default));

        // Assert
        Assert.Empty(reads.Places);
    }

    [Fact]
    public async Task ReadsFailClosedWhenTheBoundPlaceIsRemoved()
    {
        // Arrange
        var reads = new FakeReads();
        await using var weather = await WeatherAsync(reads);
        var forecast = (await weather.ResolveAsync(ForecastTool, "1"))!.Resource;
        weather.Places.Places = [weather.Places.Places[1]];
        weather.Owner.PlacesChanged();

        // Act
        await Assert.ThrowsAsync<AgentToolAccessException>(() => weather.Tool(ForecastTool).ReadAsync(weather.Handlers,
            weather.User, forecast, JsonSerializer.SerializeToElement(new { }), default));

        // Assert
        Assert.Empty(reads.Places);
    }

    private static FakeReads ForecastReads() => new()
    {
        Forecast = new(Now, new(Now, 10, 8, 18, 80, 2.54) { Condition = WeatherCondition.Rain },
            new(TimeZoneInfo.Utc, [], [.. Enumerable.Range(0, 5).Select(day =>
                new DailyForecast(new DateOnly(2026, 12, 21).AddDays(day), 10, 0, 40, 16.09344, null, null, null))]))
    };

    private static FakeReads LongAlertReads()
    {
        var alert = Alert(new string('x', 159) + " y", Now.AddHours(6)) with { Headline = new string('h', 399) + " z" };
        return new() { Alerts = new(Now, AlertCoverage.Covered, [alert]) };
    }

    private static FakeReads AlertReads(string status)
    {
        var expired = Alert("Expired", Now.AddHours(-1));
        return new()
        {
            Alerts = status switch
            {
                "active" => new(Now, AlertCoverage.Covered, [Alert("Winter Storm Warning", Now.AddHours(6)), expired]),
                "none-active" => new(Now, AlertCoverage.Covered, [expired]),
                "not-covered" => AlertReport.NotCovered(Now),
                _ => null
            }
        };
    }

    /// <summary>Opens a user with one place, where only the non-commercial Open-Meteo forecast is registered and it's turned off.</summary>
    private static async Task<TestWeather> NonCommercialForecastAsync()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration["Weather:AllowNonCommercialOpenMeteo"] = "false";
        var places = new FakePlaces([new(Seattle, "Home", true) { Revision = Guid.NewGuid() }]);
        var owner = new WeatherTestUser();
        WeatherTestUser.Register(builder.TayOs, places, owner);
        builder.TayOs.AddWeather().AddOpenMeteo();
        var services = builder.Services.BuildServiceProvider();
        var user = await WeatherTestUser.OpenAsync(services);
        var providers = new Choices();
        user.Features.Set<IUserProviders>(providers);
        return new(services, user, places, owner, providers);
    }

    private static WeatherAlert Alert(string name, DateTimeOffset expires) => new($"alert-{name}", name, AlertSeverity.Severe,
        $"{name} until tomorrow", "Seattle area", Now.AddHours(-2), expires, null, "NWS Seattle WA",
        new("https://alerts.example.gov/seattle"), "Long description", "Stay home");

    private static async Task<TestWeather> WeatherAsync(FakeReads reads, TemperatureUnit? unit = null)
    {
        var places = new FakePlaces([new(Seattle, "Home", true) { Revision = Guid.NewGuid() },
            new(Paris, null, false) { Revision = Guid.NewGuid() }], unit);
        var owner = new WeatherTestUser();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        WeatherTestUser.Register(builder.TayOs, places, owner);
        builder.TayOs.AddWeather().AddFeatureProvider<IWeatherPlaceFeatureContext, FakeReadsLink>();
        builder.Services.AddSingleton(reads).AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        var services = builder.Services.BuildServiceProvider();
        var user = await WeatherTestUser.OpenAsync(services);
        var providers = new Choices();
        user.Features.Set<IUserProviders>(providers);
        return new(services, user, places, owner, providers);
    }

    private sealed class TestWeather(ServiceProvider services, WeatherTestUser.OpenedUser user, FakePlaces places,
        WeatherTestUser owner, Choices providers) : IAsyncDisposable
    {
        public WeatherTestUser.OpenedUser User => user;
        public FakePlaces Places => places;
        public WeatherTestUser Owner => owner;
        public Choices Providers => providers;

        public AgentToolRegistration Tool(string id) => services.GetRequiredKeyedService<AgentToolRegistration>(id);
        public IAgentToolHandlerResolver Handlers => User.Services.GetRequiredService<IAgentToolHandlerResolver>();

        public AgentToolScopeProvider Scope(string id) => user.GetAgentToolScope(Tool(id).ResourceType)
            ?? throw new InvalidOperationException("The Weather owner link didn't set the scope.");

        public Task<AgentToolResourceGrant<AgentToolResource>?> ResolveAsync(string id, string value) =>
            Scope(id).ResolveResourceAsync(user.Id, value, default);

        public async ValueTask DisposeAsync()
        {
            await user.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class Choices : IUserProviders
    {
        public bool Enabled { get; set; } = true;

        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IntegrationProviderChoice>>([new(Forecasts, Enabled), new(Alerts, Enabled)]);

        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(Enabled);
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Serves fixed reports and records which places were read. A null report reads as unavailable.</summary>
    private sealed class FakeReads
    {
        public WeatherReport? Forecast { get; init; }
        public AlertReport? Alerts { get; init; }
        public bool Disabled { get; set; }
        public List<long> Places { get; } = [];

        public Task<T> ReadAsync<T>(long place, T? report, Func<Exception> unavailable)
        {
            if (Disabled)
                throw new ProviderDisabledException("Fake");
            Places.Add(place);
            return report is null ? throw unavailable() : Task.FromResult(report);
        }
    }

    private sealed class FakeReadsLink(FakeReads reads) : IFeatureProvider<IWeatherPlaceFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IWeatherPlaceFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var place = context.Host;
            place.Features.Set<IForecastFeature>(new Forecast(reads, place.Id));
            if (place.Id == Seattle.Id)
                place.Features.Set<IAlertFeature>(new Alert(reads, place.Id));
            return next();
        }

        private sealed class Forecast(FakeReads reads, long place) : IForecastFeature
        {
            public WeatherCredit Credit { get; } = new("Example Weather", "https://weather.example.com/", "CC BY 4.0",
                "https://creativecommons.org/licenses/by/4.0/");

            public Task<WeatherReport> ReadWeatherAsync(CancellationToken ct) =>
                reads.ReadAsync(place, reads.Forecast, static () => new WeatherUnavailableException());
        }

        private sealed class Alert(FakeReads reads, long place) : IAlertFeature
        {
            public Task<AlertReport> ReadAlertsAsync(CancellationToken ct) =>
                reads.ReadAsync(place, reads.Alerts, static () => new AlertsUnavailableException());
        }
    }
}
