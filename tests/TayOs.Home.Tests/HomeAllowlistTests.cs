using TayOs.Accounts;
using TayOs.Services;
using Xunit;

namespace TayOs.Home.Tests;

[Trait("Category", "Unit")]
public sealed class HomeAllowlistTests
{
    private static readonly HomeEntityInfo Kitchen = new("sensor.kitchen_temperature", "Kitchen temperature", "sensor", HomeEntitySensitivity.None);
    private static readonly HomeEntityInfo Alex = new("person.alex", "Alex", "person", HomeEntitySensitivity.Presence);

    [Fact]
    public async Task SearchMarksEntitiesAlreadyOnTheAllowlistAndKeepsAtMostTwentyFiveResults()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Entities.Add(Kitchen);
        host.Server.Entities.AddRange(Enumerable.Range(0, 30).Select(index =>
            new HomeEntityInfo($"sensor.kitchen_{index}", $"Kitchen {index}", "sensor", HomeEntitySensitivity.None)));
        var owner = await host.OpenAsync("house");
        await owner.Home.AddAsync("house", Kitchen.EntityId, false, default);

        // Act
        var matches = await owner.Home.SearchAsync("house", " kitchen ", default);

        // Assert
        Assert.Equal(HomeLimits.MaxSearchResults, matches.Count);
        Assert.Equal(new HomeEntityMatch(Kitchen, true), matches[0]);
        Assert.All(matches.Skip(1), match => Assert.False(match.Added));
    }

    [Fact]
    public async Task SearchResultsHaveControlCharactersRemovedFromTheirNames()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Entities.Add(Kitchen with { Name = "Kitchen\u202e\r\ntemperature" });
        var owner = await host.OpenAsync("house");

        // Act
        var match = Assert.Single(await owner.Home.SearchAsync("house", "kitchen", default));

        // Assert
        Assert.Equal("Kitchentemperature", match.Entity.Name);
    }

    [Fact]
    public async Task AddingAnEntityKeepsItOnlyForThatOwnerAndAccountAndPublishesTheChange()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Entities.Add(Kitchen);
        var owner = await host.OpenAsync("house", "cabin");
        var other = await host.OpenAsync("house");

        // Act
        var result = await owner.Home.AddAsync("house", Kitchen.EntityId, false, default);

        // Assert
        Assert.Equal(HomeAddResult.Added, result);
        var accounts = await owner.Home.ReadAsync(default);
        Assert.Equal([("cabin", 0), ("house", 1)], accounts.Select(account => (account.Alias, account.Entities.Count)));
        Assert.Empty(Assert.Single(await other.Home.ReadAsync(default)).Entities);
        Assert.Contains((owner.User.Id, HomeChangeTopics.Entities("house")), host.Changes.Published);
    }

    [Fact]
    public async Task AnAccountHoldsAtMostFiftyEntities()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var entities = Enumerable.Range(0, HomeLimits.MaxEntitiesPerAccount + 1)
            .Select(index => new HomeEntityInfo($"sensor.s{index}", $"S{index}", "sensor", HomeEntitySensitivity.None)).ToArray();
        host.Server.Entities.AddRange(entities);
        var owner = await host.OpenAsync("house");
        foreach (var entity in entities[..^1])
            await owner.Home.AddAsync("house", entity.EntityId, false, default);

        // Act
        var result = await owner.Home.AddAsync("house", entities[^1].EntityId, false, default);

        // Assert
        Assert.Equal(HomeAddResult.LimitReached, result);
        Assert.Equal(HomeLimits.MaxEntitiesPerAccount, owner.Store.Entities.Count);
    }

    [Fact]
    public async Task APresenceEntityNeedsConfirmationEvenWhenTheCallerSaysItIsNotPrivate()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Entities.Add(Alex);
        var owner = await host.OpenAsync("house");

        // Act
        var unconfirmed = await owner.Home.AddAsync("house", Alex.EntityId, false, default);

        // Assert
        Assert.Equal(HomeAddResult.NeedsConfirmation, unconfirmed);
        Assert.Empty(owner.Store.Entities);
        Assert.Equal(HomeAddResult.Added, await owner.Home.AddAsync("house", Alex.EntityId, true, default));
        Assert.Equal(HomeEntitySensitivity.Presence, Assert.Single(owner.Store.Entities).Sensitivity);
    }

    [Theory]
    [InlineData("sensor.missing", HomeAddResult.NotFound)]
    [InlineData("Sensor.Kitchen", HomeAddResult.NotFound)]
    [InlineData("sensor.kitchen/../config", HomeAddResult.NotFound)]
    public async Task EntitiesTheServerDoesNotHaveOrInvalidIdsAreNotAdded(string entityId, HomeAddResult expected)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Entities.Add(Kitchen);
        var owner = await host.OpenAsync("house");

        // Act
        var result = await owner.Home.AddAsync("house", entityId, true, default);

        // Assert
        Assert.Equal(expected, result);
        Assert.Empty(owner.Store.Entities);
    }

    [Fact]
    public async Task AnEntityDescribedThroughAReplacedGrantIsNotAdded()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Entities.Add(Kitchen);
        var owner = await host.OpenAsync("house");
        owner.Store.BeforeAdd = () => owner.Connect("house");

        // Act
        var result = await owner.Home.AddAsync("house", Kitchen.EntityId, false, default);

        // Assert
        Assert.Equal(HomeAddResult.ConnectionChanged, result);
        Assert.Empty(owner.Store.Entities);
    }

    [Fact]
    public async Task AnAccountWithoutHomeAccessCannotAddEntities()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Entities.Add(Kitchen);
        var owner = await host.OpenAsync();

        // Act
        var result = await owner.Home.AddAsync("house", Kitchen.EntityId, false, default);

        // Assert
        Assert.Equal(HomeAddResult.AccessLost, result);
    }

    [Theory]
    [InlineData(AccountProviderFailure.ReconnectRequired, true)]
    [InlineData(AccountProviderFailure.Transient, false)]
    public async Task AServerFailureDuringSearchIsReportedWithoutItsDetails(AccountProviderFailure failure, bool reconnect)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Failure = new AccountProviderException(failure);
        var owner = await host.OpenAsync("house");

        // Act
        var error = await Assert.ThrowsAsync<HomeUnavailableException>(() => owner.Home.SearchAsync("house", "kitchen", default));

        // Assert
        Assert.Equal(reconnect, error.Reconnect);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task SettingAnEmptyRoomMovesTheEntityToOther()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Entities.Add(Kitchen);
        var owner = await host.OpenAsync("house");
        await owner.Home.AddAsync("house", Kitchen.EntityId, false, default);
        await owner.Home.SetRoomAsync("house", Kitchen.EntityId, " Kitchen ", default);

        // Act
        await owner.Home.SetRoomAsync("house", Kitchen.EntityId, "  ", default);

        // Assert
        Assert.Null(Assert.Single(owner.Store.Entities).Room);
    }

    [Theory]
    [InlineData("Line\nbreak")]
    [InlineData("This room name is far too long to fit within the sixty character limit")]
    public async Task InvalidRoomNamesAreRejected(string room)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        host.Server.Entities.Add(Kitchen);
        var owner = await host.OpenAsync("house");
        await owner.Home.AddAsync("house", Kitchen.EntityId, false, default);

        // Act
        var error = await Record.ExceptionAsync(() => owner.Home.SetRoomAsync("house", Kitchen.EntityId, room, default));

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.Null(Assert.Single(owner.Store.Entities).Room);
    }
}
