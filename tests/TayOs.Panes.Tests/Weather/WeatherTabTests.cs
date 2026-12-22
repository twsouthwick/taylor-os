using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Tests.Weather;

[Trait("Category", "Unit")]
public sealed class WeatherTabTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    private static readonly WeatherLocation Oregon = new(1, "Portland", "Oregon", "United States", 45.52, -122.68);
    private static readonly WeatherLocation Maine = new(2, "Portland", "Maine", "United States", 43.66, -70.26);
    private static readonly CurrentWeather Estimate = new(Now.AddMinutes(-45), 10, null, 8, 91, 0);

    [Fact]
    public async Task SearchShowsBothMatchesAndSavesOnlyTheExplicitChoice()
    {
        var inputs = new SavedPlacesFake();
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        await tab.Find("#weather-query").InputAsync("Portland");
        await tab.Find("form").SubmitAsync();

        Assert.Equal("Portland", inputs.Query);
        Assert.Equal(["Portland, Oregon, United States", "Portland, Maine, United States"],
            tab.FindAll("[aria-labelledby=weather-results-title] li strong").Select(result => result.TextContent.Trim()));
        Assert.Empty(inputs.Places);
        Assert.Empty(inputs.Reads);
        Assert.NotEmpty(tab.FindAll("a[href='https://www.geonames.org/']"));

        await tab.Find("button[aria-label='Save Portland, Maine, United States']").ClickAsync(new());

        Assert.Equal(Maine, Assert.Single(inputs.Places).Location);
        Assert.Equal(Maine.Id, Assert.Single(inputs.Reads));
        Assert.Contains("Portland, Maine, United States", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);
    }

    [Fact]
    public async Task DefaultCanBeRenamedAndRemovedWithoutAutomaticallyChoosingAnother()
    {
        var inputs = new SavedPlacesFake(new(Oregon, "Home", true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        var tab = Render(context);

        Assert.Equal(Oregon.Id, Assert.Single(inputs.Reads));
        await tab.Find("#weather-place-label").InputAsync("West coast");
        await tab.Find("[aria-labelledby=weather-manage-title] form").SubmitAsync();
        Assert.Contains("West coast", tab.Find("[aria-labelledby=weather-conditions-title]").TextContent);

        await Button(tab, "Remove place");
        Assert.Contains("Choose a saved place", tab.Find("[data-state=weather-choose-default]").TextContent);
        Assert.Empty(tab.FindAll("[aria-labelledby=weather-conditions-title]"));
        Assert.Equal(Oregon.Id, Assert.Single(inputs.Reads));

        await tab.Find("button[aria-label='View weather for Portland, Maine, United States']").ClickAsync(new());
        await Button(tab, "Set as default");
        Assert.True(Assert.Single(inputs.Places).IsDefault);
        Assert.Empty(tab.FindAll("[data-state=weather-choose-default]"));
    }

    [Fact]
    public async Task AgesEstimatesInPlaceAndDistinguishesRealZeroMissingAndUnavailable()
    {
        var inputs = new SavedPlacesFake(new SavedWeatherPlace(Oregon, null, true));
        var clock = new FakeTimeProvider(Now);
        await using var context = CreateContext(inputs, clock);
        var tab = Render(context);
        var conditions = () => tab.Find("[aria-labelledby=weather-conditions-title]");

        Assert.Contains("Model estimates", conditions().TextContent);
        Assert.Equal(Estimate.ModelTime.ToString("O"), conditions().QuerySelector("time")?.GetAttribute("datetime"));
        Assert.Equal(["10 °C", "Unavailable", "8 km/h", "91 %", "0 mm"],
            conditions().QuerySelectorAll("dd").Select(reading => reading.TextContent));
        Assert.NotNull(conditions().QuerySelector("a[href='https://open-meteo.com/']"));
        Assert.DoesNotContain("Stale", conditions().TextContent);

        clock.Advance(TimeSpan.FromMinutes(15));
        tab.WaitForAssertion(() => Assert.Contains("Stale", conditions().TextContent));
        Assert.Single(inputs.Reads);

        inputs.Current = null;
        await Button(tab, "Refresh weather");
        Assert.NotNull(tab.Find("[data-state=weather-unavailable]"));
        Assert.DoesNotContain("Stale", conditions().TextContent);
        Assert.Empty(conditions().QuerySelectorAll("time, dd"));
    }

    [Fact]
    public async Task SwitchingPlacesDiscardsThePreviousPlacesLateRefresh()
    {
        var inputs = new SavedPlacesFake(new(Oregon, null, true), new(Maine, null, false));
        await using var context = CreateContext(inputs);
        var tab = Render(context);
        var late = new TaskCompletionSource<CurrentWeather?>(TaskCreationOptions.RunContinuationsAsynchronously);
        inputs.ReadOverride = location => location.Id == Oregon.Id ? late.Task : Task.FromResult<CurrentWeather?>(Estimate with { Temperature = 3 });
        var refresh = Button(tab, "Refresh weather");
        tab.WaitForElement("[data-state=weather-loading]");

        await tab.Find("button[aria-label='View weather for Portland, Maine, United States']").ClickAsync(new());
        late.SetResult(Estimate with { Temperature = 15 });
        await refresh;

        var detail = tab.Find("[aria-labelledby=weather-conditions-title]");
        Assert.Contains("Portland, Maine", detail.TextContent);
        Assert.Equal("3 °C", detail.QuerySelector("dd")?.TextContent);
    }

    private static Task Button(IRenderedComponent<WeatherTab> tab, string name) =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == name).ClickAsync(new());

    private static IRenderedComponent<WeatherTab> Render(BunitContext context) => context.Render<WeatherTab>(parameters => parameters
        .Add(tab => tab.Title, "Weather")
        .Add(tab => tab.Context, new([], null, default, default)));

    private static BunitContext CreateContext(SavedPlacesFake inputs, FakeTimeProvider? clock = null)
    {
        var context = new BunitContext();
        context.Services.AddLogging().AddSingleton<IWeatherPaneInputs>(inputs)
            .AddSingleton<TimeProvider>(clock ?? new(Now)).AddSingleton(Substitute.For<IPaneFailures>());
        return context;
    }

    private sealed class SavedPlacesFake(params SavedWeatherPlace[] saved) : IWeatherPaneInputs
    {
        public List<SavedWeatherPlace> Places { get; } = [..saved];
        public List<long> Reads { get; } = [];
        public CurrentWeather? Current { get; set; } = Estimate;
        public Func<WeatherLocation, Task<CurrentWeather?>>? ReadOverride { get; set; }
        public string? Query { get; private set; }

        public Task<List<SavedWeatherPlace>> ListAsync(CancellationToken ct) => Task.FromResult(Places.ToList());

        public Task<IReadOnlyList<WeatherLocation>> SearchAsync(string query, CancellationToken ct)
        {
            Query = query;
            return Task.FromResult<IReadOnlyList<WeatherLocation>>([Oregon, Maine]);
        }

        public Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct)
        {
            Places.Add(new(location, null, false));
            return Task.FromResult(SaveWeatherPlaceResult.Saved);
        }

        public Task<bool> RenameAsync(long id, string label, CancellationToken ct)
        {
            var index = Places.FindIndex(place => place.Location.Id == id);
            Places[index] = Places[index] with { Label = label };
            return Task.FromResult(true);
        }

        public Task<bool> RemoveAsync(long id, CancellationToken ct) =>
            Task.FromResult(Places.RemoveAll(place => place.Location.Id == id) != 0);

        public Task<bool> SetDefaultAsync(long id, CancellationToken ct)
        {
            for (var i = 0; i < Places.Count; i++)
                Places[i] = Places[i] with { IsDefault = Places[i].Location.Id == id };
            return Task.FromResult(true);
        }

        public Task<CurrentWeather?> ReadCurrentAsync(WeatherLocation location, CancellationToken ct)
        {
            Reads.Add(location.Id);
            return ReadOverride?.Invoke(location) ?? Task.FromResult(Current);
        }
    }
}
