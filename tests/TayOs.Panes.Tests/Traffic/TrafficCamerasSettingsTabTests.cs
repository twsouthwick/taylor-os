using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Providers;
using TayOs.Components.Panes.Traffic;
using TayOs.Services;
using TayOs.Traffic;
using TayOs.Weather;
using Xunit;

namespace TayOs.Panes.Tests.Traffic;

[Trait("Category", "Unit")]
public sealed class TrafficCamerasSettingsTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly TrafficCameraListing Summit = new("8205", "I-90 at MP 52: Snoqualmie Summit");
    private static readonly TrafficCameraListing EastSummit = new("8206", "I-90 at MP 53.4: East Snoqualmie Summit");

    [Fact]
    public async Task AnUnavailableCatalogStillAllowsRemovalWithoutSearching()
    {
        var inputs = new TrafficInputsFake { Enabled = false, SupportsBrowsing = true };
        inputs.Saved.Add(Row(1, "8205", Summit.Name, false));
        await using var context = CreateContext(inputs);

        var tab = context.Render<TrafficCamerasSettingsTab>();

        var off = tab.Find("[data-state=traffic-provider-off]");
        Assert.Contains("The WSDOT camera catalog isn't available on this server.", off.TextContent);
        var link = Assert.Single(off.QuerySelectorAll("a"));
        Assert.Equal("Open Traffic providers", link.TextContent.Trim());
        Assert.Equal("./settings/providers#provider-goal-traffic", link.GetAttribute("href"));
        Assert.Empty(tab.FindAll("#traffic-query"));
        Assert.DoesNotContain("Browse by route", tab.Markup);
        Assert.DoesNotContain(">Map<", tab.Markup);
        Assert.DoesNotContain("Near my saved places", tab.Markup);
        Assert.Equal((0, 0), (inputs.LocationReads, inputs.NearbyReads));
        Assert.Contains(Summit.Name, tab.Find("[aria-labelledby=traffic-saved-title]").TextContent);
        Assert.Empty(inputs.Queries);
        Assert.Equal(0, inputs.GroupReads);

        await tab.Find($"button[aria-label='Remove {Summit.Name}']").ClickAsync(new());
        Assert.Equal([1L], inputs.Removed);
        Assert.Contains("No saved cameras yet.", tab.Find("[data-state=traffic-saved-empty]").TextContent);
    }

    [Fact]
    public async Task OwnersTurnNearbyCamerasOnSkiResortsOnAndOffHere()
    {
        var inputs = new TrafficInputsFake { NearbyResortCameras = false };
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        var choice = tab.Find("#traffic-nearby-resorts");
        Assert.Equal("switch", choice.GetAttribute("role"));
        Assert.False(choice.HasAttribute("checked"));
        Assert.Contains("Show nearby traffic cameras on ski resorts", tab.Find(".traffic-nearby-resorts").TextContent);

        await tab.InvokeAsync(() => tab.Find("#traffic-nearby-resorts").Change(true));

        Assert.True(inputs.NearbyResortCameras);
        Assert.True(tab.Find("#traffic-nearby-resorts").HasAttribute("checked"));
        Assert.Contains("Ski resorts now show nearby traffic cameras.", tab.Find("[data-state=traffic-write-notice]").TextContent);

        await tab.InvokeAsync(() => tab.Find("#traffic-nearby-resorts").Change(false));
        Assert.False(inputs.NearbyResortCameras);
    }

    [Fact]
    public async Task WithoutSkiResortsThereIsNoNearbyResortChoice()
    {
        await using var context = CreateContext(new TrafficInputsFake());

        var tab = context.Render<TrafficCamerasSettingsTab>();

        Assert.Empty(tab.FindAll("#traffic-nearby-resorts"));
    }

    [Fact]
    public async Task WithoutARegisteredCatalogTheTabShowsTheProviderAsOff()
    {
        var inputs = new TrafficInputsFake { ProviderName = null, Enabled = false };
        await using var context = CreateContext(inputs);

        var tab = context.Render<TrafficCamerasSettingsTab>();

        Assert.Contains("No traffic camera provider is available", tab.Find("[data-state=traffic-provider-off]").TextContent);
        Assert.Empty(tab.FindAll("#traffic-query"));
    }

    [Fact]
    public async Task SearchListsNamesAndAddsOnlyTheExplicitChoice()
    {
        var inputs = new TrafficInputsFake();
        inputs.Catalog.AddRange([Summit, EastSummit]);
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        Assert.Contains("No saved cameras yet", tab.Find("[data-state=traffic-saved-empty]").TextContent);
        await tab.Find("#traffic-query").InputAsync("  snoqualmie ");
        await tab.Find("form").SubmitAsync();

        Assert.Equal(["snoqualmie"], inputs.Queries);
        Assert.Equal([Summit.Name, EastSummit.Name],
            tab.FindAll("[aria-labelledby=traffic-results-title] li strong").Select(result => result.TextContent.Trim()));
        Assert.Empty(tab.FindAll("img"));
        Assert.Empty(inputs.Saved);

        await tab.Find($"button[aria-label='Add {EastSummit.Name}']").ClickAsync(new());

        Assert.Equal([EastSummit.CameraId], inputs.Saved.Select(camera => camera.CameraId));
        Assert.Contains($"Added {EastSummit.Name}.", tab.Find("[data-state=traffic-write-notice]").TextContent);
        Assert.Contains(EastSummit.Name, tab.Find("[aria-labelledby=traffic-saved-title]").TextContent);
        Assert.True(tab.Find($"button[aria-label='{EastSummit.Name} is saved']").HasAttribute("disabled"));
        Assert.False(tab.Find($"button[aria-label='Add {Summit.Name}']").HasAttribute("disabled"));
        Assert.DoesNotContain("Browse by route", tab.Markup);
    }

    [Fact]
    public async Task BrowseShowsGroupCountsAndSharesSavedActionsAndNoticesWithSearch()
    {
        var inputs = new TrafficInputsFake { SupportsBrowsing = true };
        for (var index = 1; index < ITrafficCameras.MaxCameras; index++)
            inputs.Saved.Add(Row(index, $"{index}", $"Camera {index}", false));
        inputs.Catalog.AddRange([Summit, EastSummit]);
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        await tab.Find("#traffic-query").InputAsync("snoqualmie");
        await tab.Find("form").SubmitAsync();
        Assert.Equal(0, inputs.GroupReads);

        await tab.FindAll("button").Single(button => button.TextContent.Trim() == "Browse by route").ClickAsync(new());
        Assert.Empty(tab.FindAll("form"));
        Assert.Equal(["Choose a group", "I-90 (2)", "Other (3)"],
            tab.FindAll("#traffic-camera-group option").Select(option => option.TextContent.Trim()));
        await tab.Find("#traffic-camera-group").ChangeAsync("fixture-route");

        Assert.Equal([Summit.Name, EastSummit.Name], tab.FindAll("[aria-labelledby=traffic-group-title] li strong")
            .Select(camera => camera.TextContent.Trim()));
        await tab.Find($"button[aria-label='Add {Summit.Name}']").ClickAsync(new());
        Assert.True(tab.Find($"button[aria-label='{Summit.Name} is saved']").HasAttribute("disabled"));
        Assert.True(tab.Find($"button[aria-label='Add {EastSummit.Name}']").HasAttribute("disabled"));

        await tab.FindAll("button").Single(button => button.TextContent.Trim() == "Search by name").ClickAsync(new());
        Assert.Equal(["snoqualmie"], inputs.Queries);
        Assert.Equal("snoqualmie", tab.Find("#traffic-query").GetAttribute("value"));
        Assert.Contains($"Added {Summit.Name}.", tab.Find("[data-state=traffic-write-notice]").TextContent);
        Assert.Contains(Summit.Name, tab.Find("[aria-labelledby=traffic-saved-title]").TextContent);
        Assert.True(tab.Find($"button[aria-label='{Summit.Name} is saved']").HasAttribute("disabled"));
        Assert.Empty(tab.FindAll("#traffic-camera-group"));
    }

    [Fact]
    public async Task BrowseUsesTheCatalogUnavailableMessage()
    {
        var inputs = new TrafficInputsFake { SupportsBrowsing = true, CatalogUnavailable = true };
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        await tab.FindAll("button").Single(button => button.TextContent.Trim() == "Browse by route").ClickAsync(new());

        Assert.Contains("WSDOT's camera list is temporarily unavailable", tab.Find("[data-state=traffic-browse-error]").TextContent);
        Assert.Empty(tab.FindAll("#traffic-camera-group"));

        inputs.CatalogUnavailable = false;
        await tab.Find("[data-state=traffic-browse-error] button").ClickAsync(new());
        Assert.NotEmpty(tab.FindAll("#traffic-camera-group option"));
    }

    [Fact]
    public async Task MapZoomsToAClusterThenListsStackedCamerasWithTheSharedSavedActions()
    {
        var inputs = new TrafficInputsFake { SupportsBrowsing = true };
        var summit = Summit with { Location = new(35, -106) };
        var east = EastSummit with { Location = summit.Location };
        var nearby = new TrafficCameraListing("near", "Nearby crossing") { Location = new(35, -105.9) };
        var distant = new TrafficCameraListing("far", "Distant crossing") { Location = new(35, -99) };
        inputs.Catalog.AddRange([summit, east, nearby, distant, new("none", "Not geocoded")]);
        inputs.Saved.Add(Row(1, summit.CameraId, summit.Name, false));
        for (var index = 2; index < ITrafficCameras.MaxCameras; index++)
            inputs.Saved.Add(Row(index, index.ToString(), $"Camera {index}", false));
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        Assert.Equal(0, inputs.LocationReads);
        await Button("Map").ClickAsync(new());
        Assert.Equal("true", Button("Map").GetAttribute("aria-pressed"));
        Assert.Equal(2, tab.FindAll(".traffic-map-pin").Count);
        Assert.DoesNotContain("Not geocoded", tab.Markup);
        Assert.All(tab.FindAll("img"), image => Assert.EndsWith("world-outline.svg", image.GetAttribute("src")));
        var cluster = tab.Find($"button[aria-label='3 cameras near {summit.Name}, zoom in, 1 saved']");
        Assert.Equal("true", cluster.GetAttribute("data-saved"));
        await cluster.ClickAsync(new());

        Assert.Equal(2, tab.FindAll(".traffic-map-pin").Count);
        Assert.DoesNotContain(distant.Name, tab.Find(".traffic-map").TextContent);
        Assert.Empty(tab.FindAll($"button[aria-label='{distant.Name}, view camera']"));
        var stack = tab.Find($"button[aria-label='2 cameras near {summit.Name}, view cameras, 1 saved']");
        await stack.ClickAsync(new());
        Assert.Equal("true", stack.GetAttribute("aria-expanded"));
        var rows = tab.FindAll(".traffic-map-selection li strong");
        Assert.Equal([summit.Name, east.Name], rows.Select(row => row.TextContent));
        Assert.True(tab.Find($"button[aria-label='{summit.Name} is saved']").HasAttribute("disabled"));
        await tab.Find($"button[aria-label='Add {east.Name}']").ClickAsync(new());
        Assert.True(tab.Find($"button[aria-label='{east.Name} is saved']").HasAttribute("disabled"));

        await CloseSelection().ClickAsync(new());
        Assert.Empty(tab.FindAll(".traffic-map-selection"));
        await tab.Find($"button[aria-label='{nearby.Name}, view camera']").ClickAsync(new());
        Assert.True(tab.Find($"button[aria-label='Add {nearby.Name}']").HasAttribute("disabled"));
        await CloseSelection().ClickAsync(new());
        await Back().ClickAsync(new());
        Assert.Contains("All located cameras", tab.Markup);
        Assert.Single(tab.FindAll($"button[aria-label='{distant.Name}, view camera']"));
        Assert.Equal(1, inputs.LocationReads);

        AngleSharp.Dom.IElement Button(string text) => tab.FindAll("button").Single(button => button.TextContent.Trim() == text);
        AngleSharp.Dom.IElement Back() => tab.Find("button[aria-label='Back to the previous map level']");
        AngleSharp.Dom.IElement CloseSelection() => tab.Find("button[aria-label='Back to map pins']");
    }

    [Fact]
    public async Task WithoutLocationsTheMapExplainsWhyAndSearchStillWorks()
    {
        var inputs = new TrafficInputsFake();
        inputs.Catalog.Add(Summit);
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        await tab.FindAll("button").Single(button => button.TextContent.Trim() == "Map").ClickAsync(new());

        Assert.Contains("Camera locations are unavailable.", tab.Find("[data-state=traffic-map-unavailable]").TextContent);
        Assert.DoesNotContain("Near my saved places", tab.Markup);
        await tab.FindAll("button").Single(button => button.TextContent.Trim() == "Search by name").ClickAsync(new());
        await tab.Find("#traffic-query").InputAsync("snoqualmie");
        await tab.Find("form").SubmitAsync();
        Assert.NotNull(tab.Find($"button[aria-label='Add {Summit.Name}']"));
    }

    [Fact]
    public async Task NearbyCamerasShowDistancesSharedAddActionsAndPlacesWithoutMatches()
    {
        var inputs = new TrafficInputsFake
        {
            Nearby = [new(1, "Home", [new(Summit, 1.2), new(EastSummit, 4.5)]), new(2, "Away", [])],
        };
        inputs.Saved.Add(Row(1, Summit.CameraId, Summit.Name, false));
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        Assert.Contains("Near my saved places", tab.Markup);
        var home = tab.Find("[aria-labelledby=traffic-nearby-title-1]");
        Assert.Contains("Home", home.TextContent);
        Assert.Equal(["1.2 km", "4.5 km"], home.QuerySelectorAll(".control-list__text").Select(distance => distance.TextContent));
        Assert.True(home.QuerySelector($"button[aria-label='{Summit.Name} is saved']")!.HasAttribute("disabled"));
        Assert.Contains("No cameras within 25 km", tab.Find("[aria-labelledby=traffic-nearby-title-2]").TextContent);

        await tab.Find($"button[aria-label='Add {EastSummit.Name}']").ClickAsync(new());

        Assert.True(tab.Find($"button[aria-label='{EastSummit.Name} is saved']").HasAttribute("disabled"));
        Assert.Single(inputs.Saved, row => row.CameraId == EastSummit.CameraId);
        Assert.Equal(0, inputs.LocationReads);

        inputs.Nearby = [];
        var changes = Assert.IsType<FakeOwnerChanges>(context.Services.GetRequiredService<IOwnerChanges>());
        changes.Publish(OwnerId, IUserWeatherPlaces.Changed);
        tab.WaitForAssertion(() => Assert.DoesNotContain("Near my saved places", tab.Markup));
    }

    [Fact]
    public async Task SearchAndSavedCamerasRenderWhileTheNearbyRequestIsPending()
    {
        var savedReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nearbyReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputs = new TrafficInputsFake { SupportsBrowsing = true, SavedReady = savedReady.Task, NearbyReady = nearbyReady.Task };
        inputs.Saved.Add(Row(1, Summit.CameraId, Summit.Name, false));
        inputs.Catalog.Add(EastSummit);
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();
        Assert.NotEmpty(tab.FindAll("[data-state=traffic-loading]"));

        savedReady.SetResult();
        await inputs.NearbyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(tab.Find($"button[aria-label='Remove {Summit.Name}']"));
        Assert.Contains("Browse by route", tab.Markup);
        await tab.Find("#traffic-query").InputAsync("Snoqualmie");
        await tab.Find("form").SubmitAsync();
        Assert.NotNull(tab.Find($"button[aria-label='Add {EastSummit.Name}']"));
        Assert.False(nearbyReady.Task.IsCompleted);

        inputs.Nearby = [new(1, "Home", [new(EastSummit, 4.5)])];
        nearbyReady.SetResult();
        tab.WaitForAssertion(() => Assert.Contains("Near my saved places", tab.Markup));
    }

    [Fact]
    public async Task EmptyQueriesNoMatchesAndAnUnavailableCatalogEachExplainThemselves()
    {
        var inputs = new TrafficInputsFake();
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        await tab.Find("#traffic-query").InputAsync("   ");
        await tab.Find("form").SubmitAsync();
        Assert.Contains("Enter part of a camera name or route", tab.Find("[data-state=traffic-search-notice]").TextContent);
        Assert.Empty(inputs.Queries);

        await tab.Find("#traffic-query").InputAsync("Nowhere");
        await tab.Find("form").SubmitAsync();
        Assert.Contains("No cameras match “Nowhere”", tab.Find("[data-state=traffic-no-results]").TextContent);

        inputs.CatalogUnavailable = true;
        await tab.Find("form").SubmitAsync();
        Assert.Contains("WSDOT's camera list is temporarily unavailable", tab.Find("[data-state=traffic-search-error]").TextContent);
        Assert.Empty(tab.FindAll("[data-state=traffic-no-results]"));

        // The provider opt-in is read from saved data before the catalog; a transient read failure is also unavailable.
        inputs.CatalogUnavailable = false;
        inputs.SearchFailure = new TimeoutException();
        await tab.Find("form").SubmitAsync();
        Assert.Contains("WSDOT's camera list is temporarily unavailable", tab.Find("[data-state=traffic-search-error]").TextContent);
    }

    [Fact]
    public async Task AtTheCapAddsAreDisabledAndARejectedAddExplainsWhy()
    {
        var inputs = new TrafficInputsFake();
        for (var index = 1; index <= ITrafficCameras.MaxCameras; index++)
            inputs.Saved.Add(Row(index, $"{index}", $"Camera {index}", false));
        inputs.Catalog.Add(Summit);
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        Assert.Contains("You've saved 12 cameras", tab.Find("[data-state=traffic-limit]").TextContent);
        Assert.Contains("Saved cameras (12 of 12)", tab.Markup);
        await tab.Find("#traffic-query").InputAsync("I-90");
        await tab.Find("form").SubmitAsync();
        Assert.True(tab.Find($"button[aria-label='Add {Summit.Name}']").HasAttribute("disabled"));

        // Another session fills the last slot after this tab freed one.
        await tab.Find("button[aria-label='Remove Camera 1']").ClickAsync(new());
        Assert.Empty(tab.FindAll("[data-state=traffic-limit]"));
        inputs.ForceLimit = true;
        await tab.Find($"button[aria-label='Add {Summit.Name}']").ClickAsync(new());

        Assert.Contains("You can save up to 12 cameras. Remove one before adding another.",
            tab.Find("[data-state=traffic-write-error]").TextContent);
    }

    [Fact]
    public async Task SearchShowsEachCamerasSourceAndNotesSourcesThatAreOffOrUnavailable()
    {
        var inputs = new TrafficInputsFake();
        inputs.OtherSources.AddRange([new("fixture", "Fixture cams", true), new("off", "Paused cams", false)]);
        inputs.Catalog.Add(Summit);
        inputs.OtherCatalog.Add(Summit with { Source = "fixture" });
        inputs.Unavailable.Add("Flaky cams");
        inputs.Saved.AddRange([Row(1, Summit.CameraId, Summit.Name, false), new(2, "retired", "1", "Old camera", false)]);
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        Assert.Contains("The Paused cams camera catalog isn't available on this server.",
            tab.Find("[data-state=traffic-source-off-off]").TextContent);
        Assert.Empty(tab.FindAll("[data-state=traffic-provider-off]"));
        var saved = tab.FindAll("[aria-labelledby=traffic-saved-title] li");
        Assert.Contains("WSDOT", saved[0].TextContent);
        Assert.Contains("Source unavailable", saved[1].TextContent);
        Assert.Contains("Searches the WSDOT and Fixture cams camera lists.", tab.Find("#traffic-search-help").TextContent);

        await tab.Find("#traffic-query").InputAsync("summit");
        await tab.Find("form").SubmitAsync();

        Assert.Contains("The Flaky cams camera list is temporarily unavailable. Cameras from other sources are shown.",
            tab.Find("[data-state=traffic-search-partial]").TextContent);
        var results = tab.FindAll("[aria-labelledby=traffic-results-title] li");
        Assert.Equal(2, results.Count);
        Assert.Contains("WSDOT", results[0].TextContent);
        Assert.True(results[0].QuerySelector($"button[aria-label='{Summit.Name} is saved']")!.HasAttribute("disabled"));
        Assert.Contains("Fixture cams", results[1].TextContent);
        await tab.Find($"button[aria-label='Add {Summit.Name}']").ClickAsync(new());

        Assert.Equal([("wsdot", Summit.CameraId), ("retired", "1"), ("fixture", Summit.CameraId)],
            inputs.Saved.Select(camera => (camera.Source, camera.CameraId)));

        await tab.Find("button[aria-label='Remove Old camera']").ClickAsync(new());
        Assert.Equal([2L], inputs.Removed);
    }

    [Fact]
    public async Task ChangingTheEnabledSourcesClearsSearchResultsAndRereadsNearbyCameras()
    {
        var inputs = new TrafficInputsFake();
        inputs.OtherSources.Add(new("fixture", "Fixture cams", true));
        inputs.Catalog.Add(Summit);
        inputs.OtherCatalog.Add(Summit with { Source = "fixture" });
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();
        tab.WaitForAssertion(() => Assert.Equal(1, inputs.NearbyReads));
        await tab.Find("#traffic-query").InputAsync("summit");
        await tab.Find("form").SubmitAsync();
        Assert.Equal(2, tab.FindAll("[aria-labelledby=traffic-results-title] li").Count);

        inputs.OtherSources[0] = new("fixture", "Fixture cams", false);
        var changes = Assert.IsType<FakeOwnerChanges>(context.Services.GetRequiredService<IOwnerChanges>());
        changes.Publish(OwnerId, IUserProviders.Changed);

        tab.WaitForAssertion(() =>
        {
            Assert.NotNull(tab.Find("[data-state=traffic-source-off-fixture]"));
            Assert.Empty(tab.FindAll("[aria-labelledby=traffic-results-title]"));
            Assert.Equal(2, inputs.NearbyReads);
        });
    }

    [Fact]
    public async Task ASelectedGroupsFailureNamesOnlyItsSource()
    {
        var inputs = new TrafficInputsFake { SupportsBrowsing = true, GroupUnavailable = true };
        inputs.OtherSources.Add(new("fixture", "Fixture cams", true));
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        await tab.FindAll("button").Single(button => button.TextContent.Trim() == "Browse by route").ClickAsync(new());
        await tab.Find("#traffic-camera-group").ChangeAsync("fixture:north");

        var error = tab.Find("[data-state=traffic-browse-error]").TextContent;
        Assert.Contains("Fixture cams's camera list is temporarily unavailable", error);
        Assert.DoesNotContain("WSDOT", error);
    }

    [Fact]
    public async Task ASavedCamerasDetailExplainsThatItsSourceIsOff()
    {
        var inputs = new TrafficInputsFake();
        inputs.OtherSources.Add(new("off", "Paused cams", false));
        inputs.Saved.AddRange([Row(1, Summit.CameraId, Summit.Name, false),
            new(2, "off", "7", "Paused camera", false) { ResumeRequired = true, SourceName = "Paused cams" }]);
        await using var context = CreateContext(inputs);

        var tab = context.Render<TrafficCamerasSettingsTab>(parameters => parameters
            .Add(pane => pane.ConnectionDetailSelection, new ConnectionSelection(ConnectionDetailKind.Row, "2")));

        Assert.Contains("The Paused cams camera catalog isn't available on this server.",
            tab.Find("[data-state=traffic-source-off-off]").TextContent);
        Assert.NotNull(tab.Find("[data-state=traffic-source-off-off] a"));
        Assert.Empty(tab.FindAll("button[aria-label='Resume Paused camera']"));
    }

    [Fact]
    public async Task ADelistedCameraIsMarkedAndCanStillBeRemoved()
    {
        var inputs = new TrafficInputsFake();
        inputs.Saved.AddRange([Row(1, "8205", Summit.Name, false), Row(2, "1234", "Retired camera", true)]);
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        var rows = tab.FindAll("[aria-labelledby=traffic-saved-title] li");
        Assert.DoesNotContain("No longer listed", rows[0].TextContent);
        Assert.Contains("No longer listed by WSDOT", rows[1].TextContent);

        await tab.Find("button[aria-label='Remove Retired camera']").ClickAsync(new());

        Assert.Equal([2L], inputs.Removed);
        Assert.DoesNotContain("No longer listed", tab.Markup);
    }

    private const string Source = "wsdot";

    private static TrafficCameraRow Row(long id, string cameraId, string name, bool noLongerListed) =>
        new(id, Source, cameraId, name, noLongerListed) { SourceName = "WSDOT" };

    private static BunitContext CreateContext(TrafficInputsFake inputs)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLogging().AddSingleton<ITrafficSettingsInputs>(inputs)
            .AddSingleton(Failures())
            .AddSingleton(new PaneRoutes([new SettingsPaneView([new TayOs.Components.Panes.Settings.ConnectionsSection(), new TrafficCamerasSection(), new ProvidersSection()])]))
            .AddSingleton<IOwnerChanges>(new FakeOwnerChanges(OwnerId));
        context.AddCurrentUser(OwnerId);
        return context;
    }

    private static IPaneFailures Failures()
    {
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        return failures;
    }

    private sealed class TrafficInputsFake : ITrafficSettingsInputs
    {
        private long _nextId = 100;

        public string? ProviderName { get; init; } = "WSDOT";
        public bool Enabled { get; init; } = true;
        public bool SupportsBrowsing { get; init; }
        public bool? NearbyResortCameras { get; set; }
        public int GroupReads { get; private set; }
        public int LocationReads { get; private set; }
        public int NearbyReads { get; private set; }
        public Task SavedReady { get; init; } = Task.CompletedTask;
        public Task NearbyReady { get; init; } = Task.CompletedTask;
        public TaskCompletionSource NearbyStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<TrafficNearbyPlace> Nearby { get; set; } = [];
        public bool CatalogUnavailable { get; set; }
        public bool GroupUnavailable { get; init; }
        public Exception? SearchFailure { get; set; }
        public bool ForceLimit { get; set; }
        public List<TrafficCameraRow> Saved { get; } = [];
        public List<TrafficCameraListing> Catalog { get; } = [];
        public List<TrafficSource> OtherSources { get; } = [];
        public List<TrafficCameraListing> OtherCatalog { get; } = [];
        public List<string> Unavailable { get; } = [];
        public List<string> Queries { get; } = [];
        public List<long> Removed { get; } = [];

        public async Task<TrafficSettingsData> ReadAsync(CancellationToken ct)
        {
            await SavedReady.WaitAsync(ct);
            return new([.. ProviderName is { } name ? [new(Source, name, Enabled) { SupportsBrowsing = SupportsBrowsing }] : Array.Empty<TrafficSource>(),
                .. OtherSources], [.. Saved]) { NearbyResortCameras = NearbyResortCameras };
        }

        public Task<TrafficResults<TrafficCameraGroup>> ListGroupsAsync(CancellationToken ct)
        {
            GroupReads++;
            if (CatalogUnavailable)
                throw new TrafficCatalogUnavailableException();
            return Task.FromResult(Results<TrafficCameraGroup>(GroupUnavailable
                ? [new("wsdot:route", "I-90", 2), new("fixture:north", "North", 1)]
                : [new("fixture-route", "I-90", 2), new("fallback", "Other", 3)]));
        }

        public Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(string groupId, CancellationToken ct) =>
            GroupUnavailable ? throw new TrafficCatalogUnavailableException()
                : Task.FromResult<IReadOnlyList<TrafficCameraListing>>(groupId == "fixture-route" ? Tagged(Catalog) : []);

        public Task<TrafficResults<TrafficCameraListing>> ListLocatedAsync(CancellationToken ct)
        {
            LocationReads++;
            return Task.FromResult(Results(Tagged(Catalog)));
        }

        public async Task<TrafficResults<TrafficNearbyPlace>> ListNearbyAsync(CancellationToken ct)
        {
            NearbyReads++;
            NearbyStarted.TrySetResult();
            await NearbyReady.WaitAsync(ct);
            return Results<TrafficNearbyPlace>([.. Nearby.Select(place => place with
            {
                Cameras = [.. place.Cameras.Select(entry => entry with { Camera = entry.Camera with { Source = Source } })],
            })]);
        }

        public Task<TrafficResults<TrafficCameraListing>> SearchAsync(string query, CancellationToken ct)
        {
            Queries.Add(query);
            if (SearchFailure is { } failure)
                throw failure;
            if (CatalogUnavailable)
                throw new TrafficCatalogUnavailableException();
            return Task.FromResult(Results<TrafficCameraListing>([.. Tagged(Catalog).Concat(OtherCatalog)
                .Where(camera => camera.Name.Contains(query, StringComparison.OrdinalIgnoreCase))]));
        }

        private TrafficResults<T> Results<T>(IReadOnlyList<T> items) => new(items, [.. Unavailable]);

        private static IReadOnlyList<TrafficCameraListing> Tagged(IEnumerable<TrafficCameraListing> cameras) =>
            [.. cameras.Select(camera => camera with { Source = Source })];

        public Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(TrafficCameraListing camera, CancellationToken ct)
        {
            if (Saved.Any(saved => saved.Source == camera.Source && saved.CameraId == camera.CameraId))
                return Task.FromResult<(AddTrafficCameraResult, long?)>((AddTrafficCameraResult.AlreadySaved, null));
            if (ForceLimit || Saved.Count >= ITrafficCameras.MaxCameras)
                return Task.FromResult<(AddTrafficCameraResult, long?)>((AddTrafficCameraResult.LimitReached, null));
            var id = _nextId++;
            Saved.Add(Row(id, camera.CameraId, camera.Name, false) with
            {
                Source = camera.Source,
                SourceName = OtherSources.FirstOrDefault(source => source.Id == camera.Source)?.Name ?? "WSDOT",
            });
            return Task.FromResult<(AddTrafficCameraResult, long?)>((AddTrafficCameraResult.Added, id));
        }

        public Task<bool> RemoveAsync(long id, CancellationToken ct)
        {
            Removed.Add(id);
            return Task.FromResult(Saved.RemoveAll(camera => camera.Id == id) > 0);
        }

        public Task SetNearbyResortCamerasAsync(bool show, CancellationToken ct)
        {
            NearbyResortCameras = show;
            return Task.CompletedTask;
        }

        public Task<bool> ResumeAsync(long id, CancellationToken ct)
        {
            var index = Saved.FindIndex(camera => camera.Id == id && camera.ResumeRequired);
            if (index < 0) return Task.FromResult(false);
            Saved[index] = Saved[index] with { ResumeRequired = false };
            return Task.FromResult(true);
        }
    }
}
