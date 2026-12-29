using Bunit;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Providers;
using TayOs.Components.Panes.Traffic;
using TayOs.Services;
using TayOs.Traffic;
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
        inputs.Saved.Add(new(1, "8205", Summit.Name, false));
        await using var context = CreateContext(inputs);

        var tab = context.Render<TrafficCamerasSettingsTab>();

        var off = tab.Find("[data-state=traffic-provider-off]");
        Assert.Contains("The WSDOT camera catalog isn't available on this server.", off.TextContent);
        var link = Assert.Single(off.QuerySelectorAll("a"));
        Assert.Equal("Open Traffic providers", link.TextContent.Trim());
        Assert.Equal("./settings/providers#provider-goal-traffic", link.GetAttribute("href"));
        Assert.Empty(tab.FindAll("#traffic-query"));
        Assert.DoesNotContain("Browse by route", tab.Markup);
        Assert.Contains(Summit.Name, tab.Find("[aria-labelledby=traffic-saved-title]").TextContent);
        Assert.Empty(inputs.Queries);
        Assert.Equal(0, inputs.GroupReads);

        await tab.Find($"button[aria-label='Remove {Summit.Name}']").ClickAsync(new());
        Assert.Equal([1L], inputs.Removed);
        Assert.Contains("No saved cameras yet.", tab.Find("[data-state=traffic-saved-empty]").TextContent);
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

        Assert.Equal([EastSummit.CameraId], inputs.Saved.Select(camera => camera.CatalogId));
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
            inputs.Saved.Add(new(index, $"{index}", $"Camera {index}", false));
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
            inputs.Saved.Add(new(index, $"{index}", $"Camera {index}", false));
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
    public async Task ADelistedCameraIsMarkedAndCanStillBeRemoved()
    {
        var inputs = new TrafficInputsFake();
        inputs.Saved.AddRange([new(1, "8205", Summit.Name, false), new(2, "1234", "Retired camera", true)]);
        await using var context = CreateContext(inputs);
        var tab = context.Render<TrafficCamerasSettingsTab>();

        var rows = tab.FindAll("[aria-labelledby=traffic-saved-title] li");
        Assert.DoesNotContain("No longer listed", rows[0].TextContent);
        Assert.Contains("No longer listed by WSDOT", rows[1].TextContent);

        await tab.Find("button[aria-label='Remove Retired camera']").ClickAsync(new());

        Assert.Equal([2L], inputs.Removed);
        Assert.DoesNotContain("No longer listed", tab.Markup);
    }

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
        public int GroupReads { get; private set; }
        public bool CatalogUnavailable { get; set; }
        public Exception? SearchFailure { get; set; }
        public bool ForceLimit { get; set; }
        public List<TrafficCameraRow> Saved { get; } = [];
        public List<TrafficCameraListing> Catalog { get; } = [];
        public List<string> Queries { get; } = [];
        public List<long> Removed { get; } = [];

        public Task<TrafficSettingsData> ReadAsync(CancellationToken ct) =>
            Task.FromResult(new TrafficSettingsData(ProviderName, Enabled, [.. Saved]) { SupportsBrowsing = SupportsBrowsing });

        public Task<IReadOnlyList<TrafficCameraGroup>> ListGroupsAsync(CancellationToken ct)
        {
            GroupReads++;
            if (CatalogUnavailable)
                throw new TrafficCatalogUnavailableException();
            return Task.FromResult<IReadOnlyList<TrafficCameraGroup>>([new("fixture-route", "I-90", 2), new("fallback", "Other", 3)]);
        }

        public Task<IReadOnlyList<TrafficCameraListing>> ListGroupAsync(string groupId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TrafficCameraListing>>(groupId == "fixture-route" ? Catalog : []);

        public Task<IReadOnlyList<TrafficCameraListing>> SearchAsync(string query, CancellationToken ct)
        {
            Queries.Add(query);
            if (SearchFailure is { } failure)
                throw failure;
            if (CatalogUnavailable)
                throw new TrafficCatalogUnavailableException();
            return Task.FromResult<IReadOnlyList<TrafficCameraListing>>(
                [.. Catalog.Where(camera => camera.Name.Contains(query, StringComparison.OrdinalIgnoreCase))]);
        }

        public Task<AddTrafficCameraResult> AddAsync(TrafficCameraListing camera, CancellationToken ct)
        {
            if (Saved.Any(saved => saved.CatalogId == camera.CameraId))
                return Task.FromResult(AddTrafficCameraResult.AlreadySaved);
            if (ForceLimit || Saved.Count >= ITrafficCameras.MaxCameras)
                return Task.FromResult(AddTrafficCameraResult.LimitReached);
            Saved.Add(new(_nextId++, camera.CameraId, camera.Name, false));
            return Task.FromResult(AddTrafficCameraResult.Added);
        }

        public Task<bool> RemoveAsync(long id, CancellationToken ct)
        {
            Removed.Add(id);
            return Task.FromResult(Saved.RemoveAll(camera => camera.Id == id) > 0);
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
