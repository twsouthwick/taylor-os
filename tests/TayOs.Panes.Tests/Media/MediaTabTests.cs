using Bunit;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Components.Panes.Media;
using TayOs.Media;
using Xunit;
using static TayOs.Panes.Tests.Media.MediaFakes;

namespace TayOs.Panes.Tests.Media;

[Trait("Category", "Unit")]
public sealed class MediaTabTests
{
    private readonly Guid _owner = Guid.NewGuid();

    [Fact]
    public void ContinueWatchingAndEachLibrarysRecentTitlesAreShelvesIncludingEmptyLibraries()
    {
        // Arrange
        var inputs = new MediaInputs(Account("den", "Den", [Item("a1", "Halfway", 0.5)],
            Library("movies", "Movies", Item("m1", "New movie")), Library("shows", "Shows")));
        using var ui = CreateContext(_owner, inputs, out _);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var controls = tab.PaneControls();
        Assert.Equal(PaneRegion.CommandActions, Assert.Single(controls.OfType<PaneButtonControl>(), c => c.Id == "media-refresh").Region);
        var shelves = Shelves(controls);
        Assert.Equal([
            ("media-continue-den", "Continue watching", 1, "Nothing to continue watching."),
            ("media-library-den-movies", "Recently added in Movies", 1, "Nothing new in this library."),
            ("media-library-den-shows", "Recently added in Shows", 0, "Nothing new in this library.")
        ], shelves.Select(shelf => (shelf.Id, shelf.Model.Title, shelf.Model.Items.Count, shelf.Model.EmptyText)));
    }

    [Fact]
    public void AnUnavailableServerIsReportedAndItsLibrariesSayTheyAreUnavailable()
    {
        // Arrange
        var inputs = new MediaInputs(Account("den", "Den", [], Library("movies", "Movies")) with
        {
            Status = MediaSourceStatus.Unavailable,
            Libraries = [new(new("movies", "Movies"), MediaSourceStatus.Unavailable, [])]
        }, Account("cabin", "Cabin", [Item("c1", "Cabin film")]));
        using var ui = CreateContext(_owner, inputs, out _);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var controls = tab.PaneControls();
        var status = Assert.Single(controls.OfType<PaneStateControl>());
        Assert.Equal(("media-status-den", PaneStateKind.Error), (status.Id, status.Kind));
        Assert.Contains("couldn't be reached", status.Text);
        var shelves = Shelves(controls);
        Assert.Equal("This library is unavailable right now.", shelves.Single(s => s.Id == "media-library-den-movies").Model.EmptyText);
        Assert.Equal("Continue watching · Cabin", shelves.Single(s => s.Id == "media-continue-cabin").Model.Title);
    }

    [Fact]
    public void WithoutAMediaAccountThePaneOffersSetup()
    {
        // Arrange
        using var ui = CreateContext(_owner, new MediaInputs(), out _);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var empty = Assert.Single(tab.PaneControls().OfType<PaneStateControl>());
        Assert.Equal(("media-no-accounts", PaneStateKind.Empty), (empty.Id, empty.Kind));
        Assert.DoesNotContain(tab.PaneControls(), control => control.Id == "media-refresh");
    }

    [Fact]
    public async Task RefreshReadsTheServerAgain()
    {
        // Arrange
        var inputs = new MediaInputs(Account("den", "Den", [Item("a1", "Halfway")]));
        using var ui = CreateContext(_owner, inputs, out _);
        ui.StubPaneShell();
        var tab = Render(ui);
        inputs.Data = new([Account("den", "Den", [Item("a2", "Something else")])], []);
        var refresh = tab.PaneControls().OfType<PaneButtonControl>().Single(c => c.Id == "media-refresh");

        // Act
        await tab.InvokeAsync(() => refresh.Button.Click.InvokeAsync());

        // Assert
        Assert.Equal(2, inputs.OverviewReads);
        Assert.Equal(0, inputs.ContinueWatchingReads);
        Assert.Equal("Something else", Assert.Single(Shelves(tab.PaneControls()).Single().Model.Items).Title);
    }

    [Fact]
    public void TilesOpenTheTitleOnTheServerInANewTabWithAPosterAndProgress()
    {
        // Arrange
        var inputs = new MediaInputs(Account("den", "Den", [Item("a1", "Halfway", 0.42)]));
        using var ui = CreateContext(_owner, inputs, out _);
        ui.StubPaneShell("media-continue-den");

        // Act
        var tab = Render(ui);

        // Assert
        tab.WaitForAssertion(() =>
        {
            var link = tab.Find("[aria-labelledby=media-continue-den-title] a.media-tile");
            Assert.Equal("https://media.example.test/web/#/details?id=a1", link.GetAttribute("href"));
            Assert.Equal("_blank", link.GetAttribute("target"));
            Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
            Assert.Equal("/images/den.a1", link.QuerySelector("img")?.GetAttribute("src"));
            Assert.Equal("42", link.QuerySelector("[role=progressbar]")?.GetAttribute("aria-valuenow"));
            Assert.Empty(tab.FindAll("button, video, audio"));
        });
    }

    private static (string Id, MediaShelfModel Model)[] Shelves(IReadOnlyList<PaneControl> controls) =>
        [.. controls.Select(control => (control.Id, Model: control.GetType().GetProperty("Model")?.GetValue(control) as MediaShelfModel))
            .Where(shelf => shelf.Model is not null).Select(shelf => (shelf.Id, shelf.Model!))];

    private IRenderedComponent<MediaTab> Render(BunitContext ui) =>
        ui.Render<MediaTab>(parameters => parameters
            .Add(component => component.Title, "Media")
            .Add(component => component.Context, new PaneViewContext([], null, default, default, OwnerId: _owner)));
}
