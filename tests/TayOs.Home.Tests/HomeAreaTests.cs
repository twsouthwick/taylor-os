using TayOs.Accounts;
using Xunit;

namespace TayOs.Home.Tests;

[Trait("Category", "Unit")]
public sealed class HomeAreaTests
{
    private static readonly HomeEntityInfo Kitchen = new("sensor.kitchen_temperature", "Kitchen temperature", "sensor", HomeEntitySensitivity.None);
    private static readonly HomeEntityInfo Hall = new("light.hall", "Hall", "light", HomeEntitySensitivity.None);

    [Fact]
    public async Task ARefreshSavesEachChosenEntitysAreaAndEntitiesWithoutOneGoUnderOther()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen, Hall);
        host.Server.Areas[Kitchen.EntityId] = " Kitchen\u0007 ";

        // Act
        await owner.RefreshAsync("house");

        // Assert
        Assert.Equal([("Kitchen", "Kitchen"), (null, "Other")],
            owner.Store.Entities.Select(entity => (entity.Area, entity.Group)));
        Assert.Equal([Kitchen.EntityId, Hall.EntityId], Assert.Single(host.Server.AreaLookups));
        Assert.All(owner.Store.Entities, entity => Assert.Equal(HomeTestHost.Now, entity.AreaCheckedAt));
    }

    [Fact]
    public async Task AnOwnerRoomLabelOverridesTheArea()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        host.Server.Areas[Kitchen.EntityId] = "Kitchen";
        await owner.Home.SetRoomAsync("house", Kitchen.EntityId, "Pantry", default);

        // Act
        await owner.RefreshAsync("house");

        // Assert
        var entity = Assert.Single(owner.Store.Entities);
        Assert.Equal(("Kitchen", "Pantry"), (entity.Area, entity.Group));
    }

    [Fact]
    public async Task ARefreshLooksAreasUpAgainOnlyAfterAnHour()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        await owner.RefreshAsync("house");
        host.Clock.Advance(TimeSpan.FromMinutes(59));
        await owner.RefreshAsync("house");
        host.Server.Areas[Kitchen.EntityId] = "Kitchen";
        host.Clock.Advance(TimeSpan.FromMinutes(1));

        // Act
        await owner.RefreshAsync("house");

        // Assert
        Assert.Equal(2, host.Server.AreaLookups.Count);
        Assert.Equal("Kitchen", Assert.Single(owner.Store.Entities).Area);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task TheOwnersRefreshLooksAreasUpEvenWhenItJoinsAQueuedScheduledRefresh(bool scheduled, int lookups)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        await owner.RefreshAsync("house");
        await owner.AdmitAsync("house", scheduled: true);
        await owner.AdmitAsync("house", scheduled);

        // Act
        await owner.RefreshAsync("house");

        // Assert
        Assert.Equal(lookups, host.Server.AreaLookups.Count);
    }

    [Fact]
    public async Task ARefreshLooksUpANewlyAddedEntitysArea()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        await owner.RefreshAsync("house");
        host.Server.Entities.Add(Hall);
        await owner.Home.AddAsync("house", Hall.EntityId, false, default);

        // Act
        await owner.RefreshAsync("house");

        // Assert
        Assert.Equal(2, host.Server.AreaLookups.Count);
    }

    [Theory]
    [InlineData(AccountProviderFailure.Incomplete)]
    [InlineData(AccountProviderFailure.ReconnectRequired)]
    public async Task AFailedLookupKeepsTheLastAreasAndTheNewReadingsAndWaitsAnHourToRetry(AccountProviderFailure failure)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        host.Server.Areas[Kitchen.EntityId] = "Kitchen";
        await owner.RefreshAsync("house");
        host.Clock.Advance(HomeLimits.AreaCheckInterval);
        host.Server.AreaFailure = new AccountProviderException(failure);
        host.Server.Readings[Kitchen.EntityId] = new(HomeReadingKind.Value, "23");
        await owner.RefreshAsync("house");
        host.Clock.Advance(TimeSpan.FromMinutes(59));

        // Act
        await owner.RefreshAsync("house");

        // Assert
        Assert.Equal(2, host.Server.AreaLookups.Count);
        var entity = Assert.Single(owner.Store.Entities);
        Assert.Equal(("Kitchen", "23", HomeSourceStatus.Fresh), (entity.Area, entity.State!.Value, entity.State.Status));
        Assert.Equal(HomeTestHost.Now + HomeLimits.AreaCheckInterval, entity.AreaCheckedAt);
    }

    private static async Task<HomeTestHost.Owner> AddAsync(HomeTestHost host, params HomeEntityInfo[] entities)
    {
        host.Server.Entities.AddRange(entities);
        var owner = await host.OpenAsync("house");
        foreach (var entity in entities)
            Assert.Equal(HomeAddResult.Added, await owner.Home.AddAsync("house", entity.EntityId, true, default));
        return owner;
    }
}
