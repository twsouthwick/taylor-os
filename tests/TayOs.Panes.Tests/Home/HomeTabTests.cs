using Bunit;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Home;
using TayOs.Components.Panes.Layout;
using TayOs.Home;
using TayOs.Models;
using TayOs.Services;
using Xunit;
using static TayOs.Panes.Tests.Home.HomeFakes;

namespace TayOs.Panes.Tests.Home;

[Trait("Category", "Unit")]
public sealed class HomeTabTests
{
    private readonly Guid _owner = Guid.NewGuid();
    private readonly IAgentOrchestratorService _jobs = Substitute.For<IAgentOrchestratorService>();

    [Fact]
    public void ChosenEntitiesAreGroupedByRoomWithOtherLastAndShowTheirStateUnitAndLastChange()
    {
        // Arrange
        var inputs = new HomeInputs(Account(
            Entity("sensor.kitchen_temperature", "Kitchen temperature", "Kitchen", Value("21.5", "°C", TimeSpan.FromMinutes(5))),
            Entity("binary_sensor.front_door", "Front door", "Entry", Value("off")),
            Entity("sensor.lock_battery", "Lock battery", null, Value("8", "%"))));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var rooms = tab.PaneControls().OfType<PaneListControl>().ToArray();
        Assert.Equal(["Entry", "Kitchen", "Other"], rooms.Select(room => room.Title));
        Assert.Equal(["Front door: off", "Kitchen temperature: 21.5 °C · changed 5 min ago", "Lock battery: 8 %"],
            rooms.SelectMany(room => room.Rows).Select(row => $"{row.Title}: {row.Text}"));
        Assert.All(rooms.SelectMany(room => room.Rows), row => Assert.Null(row.Actions));
        Assert.Equal(PaneRegion.Main, Assert.Single(rooms.Select(room => room.Region).Distinct()));
    }

    [Fact]
    public void EntitiesAreGroupedByTheirHomeAssistantAreaUnlessTheOwnerLabelledARoom()
    {
        // Arrange
        var inputs = new HomeInputs(Account(
            Entity("light.kitchen", "Kitchen light", null, Value("on"), area: "Kitchen"),
            Entity("sensor.pantry", "Pantry", "Pantry", Value("4"), area: "Kitchen"),
            Entity("sensor.spare", "Spare", null, Value("1"))));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        Assert.Equal([("Kitchen", "Kitchen light"), ("Pantry", "Pantry"), ("Other", "Spare")],
            tab.PaneControls().OfType<PaneListControl>().SelectMany(room => room.Rows.Select(row => (room.Title, row.Title))));
    }

    [Fact]
    public void PresenceEntitiesShowOnlyHomeOrAwayAndAreMarkedPrivate()
    {
        // Arrange
        var inputs = new HomeInputs(Account(
            Entity("person.alex", "Alex", "People", Reading(HomeReadingKind.Away), HomeEntitySensitivity.Presence),
            Entity("person.sam", "Sam", "People", Reading(HomeReadingKind.Home), HomeEntitySensitivity.Presence)));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var rows = Assert.Single(tab.PaneControls().OfType<PaneListControl>()).Rows;
        Assert.Equal([("Alex", "Away", "Private"), ("Sam", "Home", "Private")],
            rows.Select(row => (row.Title, row.Text, row.Source)));
    }

    [Fact]
    public void StaleUnavailableAndUnreadEntitiesAreMarkedClearly()
    {
        // Arrange
        var inputs = new HomeInputs(Account(
            Entity("sensor.old", "Old", null, Value("3", read: TimeSpan.FromMinutes(20))),
            Entity("sensor.gone", "Gone", null, Reading(HomeReadingKind.Unavailable)),
            Entity("sensor.new", "New", null, null)));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var rows = Assert.Single(tab.PaneControls().OfType<PaneListControl>()).Rows;
        Assert.Equal([("Gone", "Unavailable", "Unavailable"), ("New", "Not read yet", null), ("Old", "3", "Stale")],
            rows.Select(row => (row.Title, row.Text, row.Status?.Text)));
    }

    [Fact]
    public void AnUnreachableServerKeepsTheLastReadingsAndSaysTheyAreStale()
    {
        // Arrange
        var inputs = new HomeInputs(Account(
            Entity("sensor.kitchen", "Kitchen", null, Value("20", "°C", status: HomeSourceStatus.Unavailable))));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var status = Assert.IsType<PaneStateControl>(Assert.Single(tab.PaneControls(), control => control.Id == "home-status-house"));
        Assert.Equal((PaneStateKind.Error, "House: Home Assistant couldn't be reached. Showing the last readings."), (status.Kind, status.Text));
        Assert.Equal("Refresh", status.Action!.Text);
        var row = Assert.Single(Assert.Single(tab.PaneControls().OfType<PaneListControl>()).Rows);
        Assert.Equal(("20 °C", "Stale"), (row.Text, row.Status?.Text));
    }

    [Fact]
    public void ARejectedTokenLinksToTheAccountInsteadOfOfferingARefresh()
    {
        // Arrange
        var inputs = new HomeInputs(Account(Entity("sensor.kitchen", "Kitchen", null,
            Value("20", status: HomeSourceStatus.Reconnect))));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var status = Assert.IsType<PaneStateControl>(Assert.Single(tab.PaneControls(), control => control.Id == "home-status-house"));
        Assert.Contains("rejected the saved access token", status.Text);
        Assert.Equal("Update in Accounts", status.Action!.Text);
        Assert.NotNull(status.Action.Href);
    }

    [Fact]
    public async Task RefreshQueuesAHomeRefreshForThatAccount()
    {
        // Arrange
        var inputs = new HomeInputs(Account(Entity("sensor.kitchen", "Kitchen", null, Value("20"))));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        ui.StubPaneShell();
        var tab = Render(ui);
        var status = Assert.IsType<PaneStateControl>(Assert.Single(tab.PaneControls(), control => control.Id == "home-status-house"));

        // Act
        await tab.InvokeAsync(() => status.Action!.Click.InvokeAsync());

        // Assert
        await _jobs.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(request =>
            request.Kind == HomeJobKinds.Refresh && request.ConnectionAlias == "house"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void AChangeToTheAllowlistReloadsThePane()
    {
        // Arrange
        var inputs = new HomeInputs(Account(Entity("sensor.kitchen", "Kitchen", null, Value("20"))));
        using var ui = CreateContext(_owner, inputs, _jobs, out var changes);
        ui.StubPaneShell();
        var tab = Render(ui);
        inputs.Data = new([Account(Entity("sensor.kitchen", "Kitchen", null, Value("22")))], []);

        // Act
        changes.Publish(_owner, HomeChangeTopics.Entities("house"));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("22",
            Assert.Single(Assert.Single(tab.PaneControls().OfType<PaneListControl>()).Rows).Text));
        Assert.Equal(2, inputs.Reads);
    }

    [Fact]
    public void RemovingAnAccountDropsItsReadings()
    {
        // Arrange
        var inputs = new HomeInputs(Account(Entity("sensor.kitchen", "Kitchen", null, Value("20"))));
        using var ui = CreateContext(_owner, inputs, _jobs, out var changes);
        ui.StubPaneShell();
        var tab = Render(ui);
        inputs.Data = new([], []);

        // Act
        changes.Publish(_owner, ChangeTopic.Account("house"));

        // Assert
        tab.WaitForAssertion(() => Assert.Empty(tab.PaneControls().OfType<PaneListControl>()));
    }

    [Fact]
    public void AnAccountWithNoChosenDevicesLinksToHomeDevices()
    {
        // Arrange
        using var ui = CreateContext(_owner, new HomeInputs(Account()), _jobs, out _);

        // Act
        var tab = Render(ui);

        // Assert
        var empty = tab.Find("[data-state=home-no-devices]");
        Assert.Contains("Choose the devices you want to see here.", empty.TextContent);
        Assert.EndsWith("home-devices", empty.QuerySelector("a")!.GetAttribute("href"));
    }

    [Fact]
    public void TheRenderedPaneShowsRoomsAndStatesWithoutControlActions()
    {
        // Arrange
        var inputs = new HomeInputs(Account(
            Entity("lock.front", "Front lock", "Entry", Value("locked")),
            Entity("sensor.kitchen", "<b>Kitchen</b>", "Kitchen", Value("21", "°C"))));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);

        // Act
        var tab = Render(ui);

        // Assert
        Assert.Contains("locked", tab.Find("[aria-labelledby=home-room-house-0-title]").TextContent);
        Assert.Contains("<b>Kitchen</b>", tab.Find("[aria-labelledby=home-room-house-1-title]").TextContent);
        Assert.Empty(tab.FindAll("[aria-labelledby^=home-room] b"));
        Assert.Empty(tab.FindAll("[aria-labelledby^=home-room] button"));
    }

    private IRenderedComponent<HomeTab> Render(BunitContext ui, IReadOnlyList<WorkItemProgress>? jobs = null) =>
        ui.Render<HomeTab>(parameters => parameters
            .Add(component => component.Title, "Home")
            .Add(component => component.Context, new PaneViewContext(jobs ?? [], null, default, default, OwnerId: _owner)));
}
