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

    [Fact]
    public async Task ToolsAndPlaceChoicesFollowEachPlacesBoundCapability()
    {
        await using var weather = await WeatherAsync(new FakeReads());

        Assert.All(new[] { ForecastTool, AlertTool }, id => Assert.True(weather.Tool(id).HasBriefingReader));
        var forecast = weather.Scope(ForecastTool);
        var alerts = weather.Scope(AlertTool);
        Assert.Equal(new[] { "Weather forecast", "Weather alerts" }, new[] { forecast.ToolLabel, alerts.ToolLabel });
        Assert.Equal(new AgentToolScopeOption[] { new("1", "Home"), new("2", "Paris") }, await forecast.ListAsync(default));
        // Only Seattle is inside the fake alert provider's coverage.
        Assert.Equal(new AgentToolScopeOption[] { new("1", "Home"), new("2", "Paris", Disabled: true) }, await alerts.ListAsync(default));
        Assert.Null(await alerts.ResolveResourceAsync(weather.User.Id, "2", default));
    }

    [Fact]
    public async Task ForecastReadsOnlyTheBoundPlaceInTheOwnersUnitWithAttribution()
    {
        var reads = new FakeReads
        {
            Forecast = new(Now, new(Now, 10, 8, 18, 80, 2.54) { Condition = WeatherCondition.Rain },
                new(TimeZoneInfo.Utc, [], [.. Enumerable.Range(0, 5).Select(day =>
                    new DailyForecast(new DateOnly(2026, 12, 21).AddDays(day), 10, 0, 40, 16.09344, null, null, null))]))
        };
        await using var weather = await WeatherAsync(reads, TemperatureUnit.Fahrenheit);
        var grant = await weather.ResolveAsync(ForecastTool, "2");

        var result = await weather.Tool(ForecastTool).ReadAsync(weather.User.Services, weather.User, grant!.Resource,
            JsonSerializer.SerializeToElement(new { days = 2 }), default);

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
        await Assert.ThrowsAsync<AgentToolContractException>(() => weather.Tool(ForecastTool).ReadAsync(weather.User.Services,
            weather.User, grant.Resource, JsonSerializer.SerializeToElement(new { days = 8 }), default));
        await Assert.ThrowsAsync<AgentToolContractException>(() => weather.Tool(ForecastTool).ReadAsync(weather.User.Services,
            weather.User, grant.Resource, JsonSerializer.SerializeToElement(new { placeId = 1 }), default));

        var briefing = Assert.Single(await weather.Tool(ForecastTool).ReadBriefingAsync(weather.User.Services, weather.User,
            grant.Resource, default));
        Assert.Equal("Forecast for Paris", briefing.Excerpt.Title);
        Assert.Equal("https://weather.example.com/", briefing.Link);
        Assert.Contains("licensed under CC BY 4.0 (https://creativecommons.org/licenses/by/4.0/)", briefing.Excerpt.Excerpt);
    }

    [Fact]
    public async Task LongProviderTextIsBoundedWithoutDroppingAlertDetails()
    {
        var alert = Alert(new string('x', 159) + " y", Now.AddHours(6)) with { Headline = new string('h', 399) + " z" };
        await using var weather = await WeatherAsync(new FakeReads { Alerts = new(Now, AlertCoverage.Covered, [alert]) });
        var grant = await weather.ResolveAsync(AlertTool, "1");

        var result = await weather.Tool(AlertTool).ReadAsync(weather.User.Services, weather.User, grant!.Resource,
            JsonSerializer.SerializeToElement(new { }), default);

        Assert.Equal(159, result.GetProperty("alerts")[0].GetProperty("event").GetString()!.Length);
        Assert.Equal(399, result.GetProperty("alerts")[0].GetProperty("headline").GetString()!.Length);
        var excerpt = Assert.Single(await weather.Tool(AlertTool).ReadBriefingAsync(weather.User.Services, weather.User,
            grant.Resource, default)).Excerpt.Excerpt;
        Assert.StartsWith("Severity: severe. Until 2026-12-21 20:00 UTC. Issued by NWS Seattle WA. hhh", excerpt);
    }

    [Fact]
    public async Task APlaceWithoutAServableForecastIsNotSelectable()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration["Weather:AllowNonCommercialOpenMeteo"] = "false";
        var places = new FakePlaces([new(Seattle, "Home", true) { Revision = Guid.NewGuid() }]);
        WeatherTestUser.Register(builder.TayOs, places, new());
        builder.TayOs.AddWeather().AddOpenMeteo();
        await using var services = builder.Services.BuildServiceProvider();
        await using var user = await WeatherTestUser.OpenAsync(services);
        user.Features.Set<IUserProviders>(new Choices());
        var tool = services.GetRequiredKeyedService<AgentToolRegistration>(ForecastTool);
        var scope = user.GetAgentToolScope(tool.ResourceType)!;

        Assert.True(Assert.Single(await scope.ListAsync(default)).Disabled);
        Assert.Null(await scope.ResolveResourceAsync(user.Id, "1", default));
    }

    [Theory]
    [InlineData("active", "Winter Storm Warning")]
    [InlineData("none-active", null)]
    [InlineData("not-covered", null)]
    [InlineData("unavailable", null)]
    public async Task AlertsDistinguishActiveNoneActiveNotCoveredAndUnavailable(string status, string? alert)
    {
        var expired = Alert("Expired", Now.AddHours(-1));
        var reads = new FakeReads
        {
            Alerts = status switch
            {
                "active" => new(Now, AlertCoverage.Covered, [Alert("Winter Storm Warning", Now.AddHours(6)), expired]),
                "none-active" => new(Now, AlertCoverage.Covered, [expired]),
                "not-covered" => AlertReport.NotCovered(Now),
                _ => null
            }
        };
        await using var weather = await WeatherAsync(reads);
        var grant = await weather.ResolveAsync(AlertTool, "1");

        var result = await weather.Tool(AlertTool).ReadAsync(weather.User.Services, weather.User, grant!.Resource,
            JsonSerializer.SerializeToElement(new { }), default);

        Assert.Equal(status, result.GetProperty("status").GetString());
        Assert.Equal(alert is null ? Array.Empty<string?>() : [alert], result.GetProperty("alerts").EnumerateArray()
            .Select(item => item.GetProperty("event").GetString()));
        if (alert is not null)
        {
            var issuer = result.GetProperty("alerts")[0].GetProperty("issuer");
            Assert.Equal("NWS Seattle WA", issuer.GetProperty("text").GetString());
            Assert.Equal("https://alerts.example.gov/seattle", issuer.GetProperty("link").GetString());
        }
        var briefing = await weather.Tool(AlertTool).ReadBriefingAsync(weather.User.Services, weather.User, grant.Resource, default);
        Assert.NotEmpty(briefing);
        Assert.All(briefing, item => Assert.Contains("Home", item.Excerpt.Title));
    }

    [Fact]
    public async Task ResolutionFailsClosedForOtherOwnersAndUnavailableSources()
    {
        var reads = new FakeReads();
        await using var weather = await WeatherAsync(reads);
        var forecast = weather.Scope(ForecastTool);
        var alerts = weather.Scope(AlertTool);
        var revision = weather.Places.Places[0].Revision;

        Assert.Equal(revision, (await forecast.ResolveResourceAsync(weather.User.Id, "1", default))?.Revision);
        Assert.Null(await forecast.ResolveResourceAsync(Guid.NewGuid(), "1", default));
        Assert.Null(await forecast.ResolveResourceAsync(weather.User.Id, "01", default));
        Assert.Null(await forecast.ResolveResourceAsync(weather.User.Id, "3", default));

        // Turning the providers off removes the sources until they're set up again.
        weather.Providers.Enabled = false;
        Assert.Null(await forecast.ResolveResourceAsync(weather.User.Id, "1", default));
        Assert.Null(await alerts.ResolveResourceAsync(weather.User.Id, "1", default));
        Assert.All(await forecast.ListAsync(default), option => Assert.True(option.Disabled));
        weather.Providers.Enabled = true;

        // A place awaiting resume has no forecast, and resuming it changes its revision.
        weather.Places.Places = [weather.Places.Places[0] with { ResumeRequired = true }, weather.Places.Places[1]];
        weather.Owner.PlacesChanged();
        Assert.Null(await forecast.ResolveResourceAsync(weather.User.Id, "1", default));
        weather.Places.Places = [weather.Places.Places[0] with { ResumeRequired = false, Revision = Guid.NewGuid() }, weather.Places.Places[1]];
        weather.Owner.PlacesChanged();
        Assert.NotEqual(revision, (await forecast.ResolveResourceAsync(weather.User.Id, "1", default))?.Revision);
    }

    [Fact]
    public async Task ReadsFailClosedWhenTheBoundPlaceIsRemovedOrItsProviderIsTurnedOff()
    {
        var reads = new FakeReads();
        await using var weather = await WeatherAsync(reads);
        var forecast = (await weather.ResolveAsync(ForecastTool, "1"))!.Resource;
        var alerts = (await weather.ResolveAsync(AlertTool, "1"))!.Resource;

        reads.Disabled = true;
        await Assert.ThrowsAsync<AgentToolAccessException>(() => weather.Tool(ForecastTool).ReadAsync(weather.User.Services,
            weather.User, forecast, JsonSerializer.SerializeToElement(new { }), default));
        await Assert.ThrowsAsync<AgentToolAccessException>(() => weather.Tool(AlertTool).ReadAsync(weather.User.Services,
            weather.User, alerts, JsonSerializer.SerializeToElement(new { }), default));

        reads.Disabled = false;
        weather.Places.Places = [weather.Places.Places[1]];
        weather.Owner.PlacesChanged();
        await Assert.ThrowsAsync<AgentToolAccessException>(() => weather.Tool(ForecastTool).ReadAsync(weather.User.Services,
            weather.User, forecast, JsonSerializer.SerializeToElement(new { }), default));
        Assert.Empty(reads.Places);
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
