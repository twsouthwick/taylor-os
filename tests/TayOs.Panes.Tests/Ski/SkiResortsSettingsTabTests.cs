using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Ski;
using TayOs.Mountains;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Ski;

[Trait("Category", "Unit")]
public sealed class SkiResortsSettingsTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly SkiPlaceResult Skykomish = new(5, "Skykomish", "Washington, United States", 47.71, -121.36, 315);

    [Fact]
    public async Task AnEmptySavedResortListExplainsTheLimit()
    {
        // Arrange
        await using var context = CreateContext(new SkiInputsFake());

        // Act
        var tab = context.Render<SkiResortsSettingsTab>();

        // Assert
        Assert.Contains("No saved ski resorts yet.", tab.Find("[data-state=ski-saved-empty]").TextContent);
        Assert.Contains("Save up to 12 ski resorts", tab.Markup);
    }

    [Fact]
    public async Task SearchingShowsMatchingPlacesWithoutSavingAResort()
    {
        // Arrange
        var inputs = new SkiInputsFake();
        inputs.Places.Add(Skykomish);
        await using var context = CreateContext(inputs);
        var tab = context.Render<SkiResortsSettingsTab>();
        await tab.Find("#ski-query").InputAsync(" skykomish ");

        // Act
        await tab.Find("form").SubmitAsync();

        // Assert
        Assert.Equal(["skykomish"], inputs.Queries);
        Assert.Contains("Washington, United States", tab.Find("[aria-labelledby=ski-results-title]").TextContent);
        Assert.Empty(inputs.Saved);
    }

    [Fact]
    public async Task ChoosingAPlacePrefillsItsName()
    {
        // Arrange
        var inputs = new SkiInputsFake();
        inputs.Places.Add(Skykomish);
        await using var context = CreateContext(inputs);
        var tab = context.Render<SkiResortsSettingsTab>();
        await SearchForSkykomishAsync(tab);

        // Act
        await tab.Find("button[aria-label='Choose Skykomish, Washington, United States']").ClickAsync(new());

        // Assert
        Assert.Equal("Skykomish", tab.Find("#ski-add-name").GetAttribute("value"));
    }

    [Fact]
    public async Task SavingAChosenPlaceUsesTheOwnersResortNameAndConditionsLink()
    {
        // Arrange
        var inputs = new SkiInputsFake();
        inputs.Places.Add(Skykomish);
        await using var context = CreateContext(inputs);
        var tab = context.Render<SkiResortsSettingsTab>();
        await SearchForSkykomishAsync(tab);
        await tab.Find("button[aria-label='Choose Skykomish, Washington, United States']").ClickAsync(new());
        await tab.Find("#ski-add-name").InputAsync("Stevens Pass");
        await tab.Find("#ski-add-link").InputAsync("https://www.stevenspass.com/conditions");

        // Act
        await tab.Find("form").SubmitAsync();

        // Assert
        var saved = Assert.Single(inputs.Saved);
        Assert.Equal(("Stevens Pass", 47.71, -121.36, (double?)315, new Uri("https://www.stevenspass.com/conditions")),
            (saved.Name, saved.Latitude, saved.Longitude, saved.Elevation, saved.Link));
        Assert.Contains("Saved Stevens Pass.", tab.Find("[data-state=ski-write-notice]").TextContent);
        Assert.Contains("Saved resorts (1 of 12)", tab.Markup);
        Assert.Contains("www.stevenspass.com", tab.Find("[aria-labelledby=ski-saved-title]").TextContent);
        Assert.Equal("", tab.Find("#ski-query").GetAttribute("value") ?? "");
    }

    [Fact]
    public async Task ChooserSaveReturnsTheNewlySavedResortEvenWhenTwoResortsHaveTheSameName()
    {
        // Arrange
        var inputs = new SkiInputsFake();
        inputs.Places.Add(Skykomish);
        inputs.Saved.Add(new(1, "Skykomish", 47.71, -121.36, 315, null));
        await using var context = CreateContext(inputs);
        ConnectionAddResult? result = null;
        var tab = context.Render<SkiResortsSettingsTab>(parameters => parameters
            .Add(pane => pane.ConnectionDetailSelection, new(ConnectionDetailKind.Add))
            .Add(pane => pane.Context, new PaneViewContext([], null, default, default)
            {
                ConnectionAdded = EventCallback.Factory.Create<ConnectionAddResult>(this, saved => result = saved),
            }));

        await SearchForSkykomishAsync(tab);
        await tab.Find("button[aria-label='Choose Skykomish, Washington, United States']").ClickAsync(new());

        // Act
        await tab.Find("form").SubmitAsync();

        // Assert
        Assert.Equal(new ConnectionAddResult(ConnectionRoutes.Item(new SkiConnections().Id, "100"), "Saved Skykomish."), result);
    }

    [Theory]
    [InlineData("", "https://example.com/", "Enter a resort name of 1 to 80 characters.")]
    [InlineData("Stevens Pass", "http://www.stevenspass.com/", "Enter a full link that starts with https://")]
    [InlineData("Stevens Pass", "stevenspass.com", "Enter a full link that starts with https://")]
    public async Task TheFormRejectsAnEmptyNameAndANonHttpsLinkWithoutSaving(string name, string link, string error)
    {
        // Arrange
        var inputs = new SkiInputsFake();
        inputs.Places.Add(Skykomish);
        await using var context = CreateContext(inputs);
        var tab = context.Render<SkiResortsSettingsTab>();
        await SearchForSkykomishAsync(tab);
        await tab.Find("button[aria-label='Choose Skykomish, Washington, United States']").ClickAsync(new());
        await tab.Find("#ski-add-name").InputAsync(name);
        await tab.Find("#ski-add-link").InputAsync(link);

        // Act
        await tab.Find("form").SubmitAsync();

        // Assert
        Assert.Contains(error, tab.Find("[role=alert]").TextContent);
        Assert.Empty(inputs.Saved);
        Assert.Equal(link, tab.Find("#ski-add-link").GetAttribute("value"));
    }

    [Fact]
    public async Task SavedResortsShowTheirCountAndTheLimit()
    {
        // Arrange
        await using var context = CreateContext(TwoSavedResorts());

        // Act
        var tab = context.Render<SkiResortsSettingsTab>();

        // Assert
        Assert.Contains("Saved resorts (2 of 12)", tab.Markup);
    }

    [Fact]
    public async Task RenamingASavedResortTrimsTheNameAndLeavesTheOtherResortAlone()
    {
        // Arrange
        var inputs = TwoSavedResorts();
        await using var context = CreateContext(inputs);
        var tab = context.Render<SkiResortsSettingsTab>();
        await tab.Find("button[aria-label='Rename Skykomish']").ClickAsync(new());
        await tab.Find("#ski-rename-name").InputAsync("  Stevens Pass ");

        // Act
        await tab.FindAll("form").Single(form => form.QuerySelector("#ski-rename-name") is not null).SubmitAsync();

        // Assert
        Assert.Equal(["Stevens Pass", "Crystal Mountain"], inputs.Saved.Select(resort => resort.Name));
        Assert.Contains("Renamed to Stevens Pass.", tab.Find("[data-state=ski-write-notice]").TextContent);
        Assert.Empty(tab.FindAll("#ski-rename-name"));
    }

    [Fact]
    public async Task RemovingASavedResortUpdatesTheListAndShowsANotice()
    {
        // Arrange
        var inputs = TwoSavedResorts();
        await using var context = CreateContext(inputs);
        var tab = context.Render<SkiResortsSettingsTab>();

        // Act
        await tab.Find("button[aria-label='Remove Crystal Mountain']").ClickAsync(new());

        // Assert
        Assert.Equal([2L], inputs.Removed);
        Assert.Contains("Removed Crystal Mountain.", tab.Find("[data-state=ski-write-notice]").TextContent);
        Assert.DoesNotContain("Crystal Mountain", tab.Find("[aria-labelledby=ski-saved-title]").TextContent);
    }

    [Fact]
    public async Task AtTheCapTheTabExplainsTheLimitAndHidesSearch()
    {
        // Arrange
        var inputs = new SkiInputsFake();
        for (var index = 1; index <= ISkiResorts.MaxResorts; index++)
            inputs.Saved.Add(new(index, $"Resort {index}", 47, -121, null, null));
        await using var context = CreateContext(inputs);
        context.StubPaneShell();

        // Act
        var tab = context.Render<SkiResortsSettingsTab>();

        // Assert
        var controls = tab.PaneControls();
        var saved = Assert.Single(controls.OfType<PaneListControl>(), control => control.Id == "ski-saved-resorts");
        Assert.Equal(ISkiResorts.MaxResorts, saved.Rows.Count);
        Assert.Contains("You've saved 12 ski resorts, the most you can keep.",
            Assert.Single(controls.OfType<PaneStateControl>(), control => control.Id == "ski-limit").Text);
        Assert.DoesNotContain(controls, control => control.Id == "ski-search");
    }

    [Fact]
    public async Task WithoutPlaceSearchTheTabExplainsWhyResortsCantBeAddedButKeepsSavedOnes()
    {
        // Arrange
        var inputs = new SkiInputsFake { Search = SkiPlaceSearchStatus.Unregistered };
        inputs.Saved.Add(new(1, "Stevens Pass", 47.71, -121.36, null, null));
        await using var context = CreateContext(inputs);

        // Act
        var tab = context.Render<SkiResortsSettingsTab>();

        // Assert
        Assert.Contains("Place search isn't available on this server", tab.Find("[data-state=ski-search-unregistered]").TextContent);
        Assert.Empty(tab.FindAll("#ski-query"));
        Assert.NotNull(tab.Find("button[aria-label='Remove Stevens Pass']"));
    }

    [Fact]
    public async Task ATurnedOffSearchProviderLinksToConnections()
    {
        // Arrange
        var inputs = new SkiInputsFake { Search = new("Open-Meteo", false) };
        await using var context = CreateContext(inputs);

        // Act
        var tab = context.Render<SkiResortsSettingsTab>();

        // Assert
        var off = tab.Find("[data-state=ski-search-off]");
        Assert.Contains("Check Open-Meteo", off.TextContent);
        Assert.Equal("./connections", off.QuerySelector("a")!.GetAttribute("href"));
        Assert.Empty(tab.FindAll("#ski-query"));
    }

    [Fact]
    public async Task ASearchFailureIsReportedWithoutLosingTheQuery()
    {
        // Arrange
        var inputs = new SkiInputsFake { SearchFailure = new SkiPlaceSearchUnavailableException() };
        await using var context = CreateContext(inputs);
        context.StubPaneShell("ski-search");
        context.ComponentFactories.AddStub<SkiResortSearch>();
        var tab = context.Render<SkiResortsSettingsTab>();
        await tab.InvokeAsync(() => tab.ControlModel<SkiResortSearch, SkiSearchControl>().QueryChanged.InvokeAsync("Skykomish"));

        // Act
        await tab.InvokeAsync(() => tab.ControlModel<SkiResortSearch, SkiSearchControl>().Submit.InvokeAsync());

        // Assert
        Assert.Contains("Place search is temporarily unavailable",
            Assert.Single(tab.PaneControls().OfType<PaneStateControl>(), control => control.Id == "ski-search-error").Text);
        Assert.Equal("Skykomish", tab.ControlModel<SkiResortSearch, SkiSearchControl>().Query);
    }

    private static async Task SearchForSkykomishAsync(IRenderedComponent<SkiResortsSettingsTab> tab)
    {
        await tab.Find("#ski-query").InputAsync("Skykomish");
        await tab.Find("form").SubmitAsync();
    }

    private static SkiInputsFake TwoSavedResorts() => new()
    {
        Saved = { new(1, "Skykomish", 47.71, -121.36, 315, null), new(2, "Crystal Mountain", 46.93, -121.47, null, null) },
    };

    private static BunitContext CreateContext(SkiInputsFake inputs)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        context.Services.AddLogging().AddSingleton<ISkiSettingsInputs>(inputs)
            .AddSingleton(failures)
            .AddSingleton(new PaneRoutes([new TayOs.Components.Panes.Settings.ConnectionsPaneView()]))
            .AddSingleton<IOwnerChanges>(new FakeOwnerChanges(OwnerId));
        context.AddCurrentUser(OwnerId);
        return context;
    }

    private sealed class SkiInputsFake : ISkiSettingsInputs
    {
        private long _nextId = 100;

        public SkiPlaceSearchStatus Search { get; init; } = new("Open-Meteo", true);
        public Exception? SearchFailure { get; init; }
        public List<SkiPlaceResult> Places { get; } = [];
        public List<SavedSkiResort> Saved { get; } = [];
        public List<string> Queries { get; } = [];
        public List<long> Removed { get; } = [];

        public Task<IReadOnlyList<SavedSkiResort>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SavedSkiResort>>([.. Saved]);

        public Task<SkiPlaceSearchStatus> ReadSearchAsync(CancellationToken ct) => Task.FromResult(Search);

        public Task<IReadOnlyList<SkiPlaceResult>> SearchAsync(string query, CancellationToken ct)
        {
            Queries.Add(query);
            if (SearchFailure is { } failure)
                throw failure;
            return Task.FromResult<IReadOnlyList<SkiPlaceResult>>(
                [.. Places.Where(place => place.Name.Contains(query, StringComparison.OrdinalIgnoreCase))]);
        }

        public Task<(AddSkiResortResult Outcome, long? Id)> AddAsync(NewSkiResort resort, CancellationToken ct)
        {
            if (Saved.Count >= ISkiResorts.MaxResorts)
                return Task.FromResult<(AddSkiResortResult, long?)>((AddSkiResortResult.LimitReached, null));
            var id = _nextId++;
            Saved.Add(new(id, resort.Name, resort.Latitude, resort.Longitude, resort.Elevation, resort.Link));
            return Task.FromResult<(AddSkiResortResult, long?)>((AddSkiResortResult.Added, id));
        }

        public Task<bool> RenameAsync(long id, string name, CancellationToken ct)
        {
            var index = Saved.FindIndex(resort => resort.Id == id);
            if (index < 0) return Task.FromResult(false);
            Saved[index] = Saved[index] with { Name = name };
            return Task.FromResult(true);
        }

        public Task<bool> RemoveAsync(long id, CancellationToken ct)
        {
            Removed.Add(id);
            return Task.FromResult(Saved.RemoveAll(resort => resort.Id == id) > 0);
        }
    }
}
