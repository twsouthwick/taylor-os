using Bunit;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Home;
using TayOs.Home;
using TayOs.Models;
using TayOs.Services;
using Xunit;
using static TayOs.Panes.Tests.Home.HomeFakes;

namespace TayOs.Panes.Tests.Home;

[Trait("Category", "Unit")]
public sealed class HomeDevicesTabTests
{
    private static readonly HomeEntityInfo Kitchen = new("sensor.kitchen_temperature", "Kitchen temperature", "sensor", HomeEntitySensitivity.None);
    private static readonly HomeEntityInfo Alex = new("person.alex", "Alex", "person", HomeEntitySensitivity.Presence);
    private readonly Guid _owner = Guid.NewGuid();
    private readonly IAgentOrchestratorService _jobs = Substitute.For<IAgentOrchestratorService>();

    [Fact]
    public async Task SearchingAndAddingADeviceSavesItAndQueuesARefreshOfThatAccount()
    {
        // Arrange
        var inputs = new HomeInputs(Account()) { Matches = [new(Kitchen, false)] };
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);
        await tab.Find("#home-search-query").InputAsync(" kitchen ");
        await tab.Find("form").SubmitAsync();

        // Act
        await tab.Find("button[aria-label='Add Kitchen temperature']").ClickAsync(new());

        // Assert
        Assert.Equal([("house", "kitchen")], inputs.Searches);
        Assert.Equal([("house", "sensor.kitchen_temperature", false)], inputs.Adds);
        Assert.Contains("Added Kitchen temperature.", tab.Find("[data-state=home-devices-notice]").TextContent);
        await _jobs.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(request =>
            request.Kind == HomeJobKinds.Refresh && request.ConnectionAlias == "house"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ASearchThatFinishesAfterItsAccountIsRemovedIsDropped()
    {
        // Arrange
        var inputs = new HomeInputs(Account(), Cabin()) { Matches = [new(Kitchen, false)], SearchGate = new() };
        using var ui = CreateContext(_owner, inputs, _jobs, out var changes);
        var tab = Render(ui);
        await tab.Find("#home-search-query").InputAsync("kitchen");
        var search = tab.Find("form").SubmitAsync();
        inputs.Data = new([Cabin()], []);
        changes.Publish(_owner, ChangeTopic.Account("house"));
        tab.WaitForAssertion(() => Assert.Equal(2, inputs.Reads));

        // Act
        inputs.SearchGate.SetResult();
        await search;

        // Assert
        Assert.Equal([("house", "kitchen")], inputs.Searches);
        Assert.Empty(tab.FindAll("button[aria-label='Add Kitchen temperature']"));
    }

    [Fact]
    public async Task ResultsAreDroppedWhenTheirAccountIsRemoved()
    {
        // Arrange
        var inputs = new HomeInputs(Account(), Cabin()) { Matches = [new(Kitchen, false)] };
        using var ui = CreateContext(_owner, inputs, _jobs, out var changes);
        var tab = Render(ui);
        await tab.Find("#home-search-query").InputAsync("kitchen");
        await tab.Find("form").SubmitAsync();
        inputs.Data = new([Cabin()], []);

        // Act
        changes.Publish(_owner, ChangeTopic.Account("house"));

        // Assert
        tab.WaitForAssertion(() => Assert.Empty(tab.FindAll("button[aria-label='Add Kitchen temperature']")));
        Assert.Empty(inputs.Adds);
    }

    [Fact]
    public async Task AlreadyAddedResultsCannotBeAddedAgain()
    {
        // Arrange
        var inputs = new HomeInputs(Account()) { Matches = [new(Kitchen, true)] };
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);
        await tab.Find("#home-search-query").InputAsync("kitchen");

        // Act
        await tab.Find("form").SubmitAsync();

        // Assert
        Assert.True(tab.Find("button[aria-label='Kitchen temperature is already added']").HasAttribute("disabled"));
    }

    [Fact]
    public async Task APresenceDeviceIsAddedOnlyAfterTheOwnerConfirmsIt()
    {
        // Arrange
        var inputs = new HomeInputs(Account()) { Matches = [new(Alex, false)] };
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);
        await tab.Find("#home-search-query").InputAsync("alex");
        await tab.Find("form").SubmitAsync();
        await tab.Find("button[aria-label='Add Alex']").ClickAsync(new());
        Assert.Empty(inputs.Adds);
        Assert.Contains("Home shows only Home or Away", tab.Find("[aria-labelledby=home-devices-confirm-title]").TextContent);

        // Act
        await tab.Find("button[aria-label='Add private device Alex']").ClickAsync(new());

        // Assert
        Assert.Equal([("house", "person.alex", true)], inputs.Adds);
        Assert.Empty(tab.FindAll("[aria-labelledby=home-devices-confirm-title]"));
    }

    [Fact]
    public async Task CancellingThePrivateDeviceConfirmationAddsNothing()
    {
        // Arrange
        var inputs = new HomeInputs(Account()) { Matches = [new(Alex, false)] };
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);
        await tab.Find("#home-search-query").InputAsync("alex");
        await tab.Find("form").SubmitAsync();
        await tab.Find("button[aria-label='Add Alex']").ClickAsync(new());

        // Act
        await tab.FindAll("[aria-labelledby=home-devices-confirm-title] button").Single(button => button.TextContent.Trim() == "Cancel").ClickAsync(new());

        // Assert
        Assert.Empty(inputs.Adds);
        Assert.Empty(tab.FindAll("[aria-labelledby=home-devices-confirm-title]"));
    }

    [Fact]
    public async Task AServerThatReportsADeviceAsPrivateAsksForConfirmationInstead()
    {
        // Arrange
        var inputs = new HomeInputs(Account()) { Matches = [new(Kitchen, false)], AddResult = HomeAddResult.NeedsConfirmation };
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);
        await tab.Find("#home-search-query").InputAsync("kitchen");
        await tab.Find("form").SubmitAsync();

        // Act
        await tab.Find("button[aria-label='Add Kitchen temperature']").ClickAsync(new());

        // Assert
        Assert.NotNull(tab.Find("button[aria-label='Add private device Kitchen temperature']"));
        await _jobs.DidNotReceiveWithAnyArgs().QueueAsync(default!, default);
    }

    [Fact]
    public async Task AFullAllowlistSaysToRemoveADeviceFirst()
    {
        // Arrange
        var inputs = new HomeInputs(Account()) { Matches = [new(Kitchen, false)], AddResult = HomeAddResult.LimitReached };
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);
        await tab.Find("#home-search-query").InputAsync("kitchen");
        await tab.Find("form").SubmitAsync();

        // Act
        await tab.Find("button[aria-label='Add Kitchen temperature']").ClickAsync(new());

        // Assert
        Assert.Contains("You've chosen 50 devices on this account.", tab.Find("[data-state=home-devices-error]").TextContent);
    }

    [Fact]
    public async Task ARejectedTokenDuringSearchAsksTheOwnerToUpdateIt()
    {
        // Arrange
        var inputs = new HomeInputs(Account()) { SearchFailure = new HomeUnavailableException(reconnect: true) };
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);
        await tab.Find("#home-search-query").InputAsync("kitchen");

        // Act
        await tab.Find("form").SubmitAsync();

        // Assert
        Assert.Contains("rejected the saved access token", tab.Find("[data-state=home-devices-search-error]").TextContent);
    }

    [Fact]
    public async Task SettingARoomMovesTheDeviceAndClearingItMovesItToOther()
    {
        // Arrange
        var inputs = new HomeInputs(Account(Entity("sensor.kitchen_temperature", "Kitchen temperature", "Kitchen", null)));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);
        await tab.Find("button[aria-label='Set room for Kitchen temperature']").ClickAsync(new());
        await tab.Find("#home-room").InputAsync("  ");

        // Act
        await tab.Find("#home-room").Closest("form")!.SubmitAsync();

        // Assert
        Assert.Equal([("house", "sensor.kitchen_temperature", (string?)"")], inputs.Rooms);
        Assert.Contains("Moved Kitchen temperature to Other.", tab.Find("[data-state=home-devices-notice]").TextContent);
    }

    [Fact]
    public void ChosenDevicesSayWhetherTheirRoomIsTheOwnersLabelOrTheHomeAssistantArea()
    {
        // Arrange
        var inputs = new HomeInputs(Account(
            Entity("light.kitchen", "Kitchen light", null, null, area: "Kitchen"),
            Entity("sensor.pantry", "Pantry", "Pantry", null, area: "Kitchen"),
            Entity("sensor.spare", "Spare", null, null)));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);

        // Act
        var tab = Render(ui);

        // Assert
        var chosen = tab.Find("[aria-labelledby=home-devices-chosen-house-title]").TextContent;
        Assert.Contains("light.kitchen · Kitchen (from Home Assistant)", chosen);
        Assert.Contains("sensor.pantry · Pantry (your label)", chosen);
        Assert.Contains("sensor.spare · Other", chosen);
    }

    [Fact]
    public async Task ClearingTheRoomLabelReturnsTheDeviceToItsHomeAssistantArea()
    {
        // Arrange
        var inputs = new HomeInputs(Account(Entity("sensor.pantry", "Pantry", "Pantry", null, area: "Kitchen")));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);
        await tab.Find("button[aria-label='Set room for Pantry']").ClickAsync(new());
        Assert.Contains("Leave it empty to use its Home Assistant area, Kitchen.", tab.Find("#home-room").Closest("form")!.TextContent);
        await tab.Find("#home-room").InputAsync("");

        // Act
        await tab.Find("#home-room").Closest("form")!.SubmitAsync();

        // Assert
        Assert.Equal([("house", "sensor.pantry", (string?)"")], inputs.Rooms);
        Assert.Contains("Moved Pantry to Kitchen.", tab.Find("[data-state=home-devices-notice]").TextContent);
    }

    [Fact]
    public async Task RemovingADeviceDropsItFromTheAllowlist()
    {
        // Arrange
        var inputs = new HomeInputs(Account(Entity("sensor.kitchen_temperature", "Kitchen temperature", null, null)));
        using var ui = CreateContext(_owner, inputs, _jobs, out _);
        var tab = Render(ui);

        // Act
        await tab.Find("button[aria-label='Remove Kitchen temperature']").ClickAsync(new());

        // Assert
        Assert.Equal([("house", "sensor.kitchen_temperature")], inputs.Removes);
        Assert.Contains("Removed Kitchen temperature.", tab.Find("[data-state=home-devices-notice]").TextContent);
    }

    private IRenderedComponent<HomeDevicesTab> Render(BunitContext ui) =>
        ui.Render<HomeDevicesTab>(parameters => parameters
            .Add(component => component.Title, "Home devices")
            .Add(component => component.Context, new PaneViewContext([], null, default, default, OwnerId: _owner)));
}
