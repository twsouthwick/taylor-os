using TayOs.Accounts;
using TayOs.Services;
using Xunit;

namespace TayOs.Home.Tests;

[Trait("Category", "Unit")]
public sealed class HomeRefreshTests
{
    private static readonly HomeEntityInfo Kitchen = new("sensor.kitchen_temperature", "Kitchen temperature", "sensor", HomeEntitySensitivity.None);
    private static readonly HomeEntityInfo Alex = new("person.alex", "Alex", "person", HomeEntitySensitivity.Presence);
    private static readonly HomeEntityInfo Porch = new("camera.porch", "Porch", "camera", HomeEntitySensitivity.Camera);

    [Fact]
    public async Task ARefreshSavesTheLatestReadingOfEachChosenEntityAndPublishesTheChange()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        var changed = HomeTestHost.Now.AddMinutes(-5);
        host.Server.Readings[Kitchen.EntityId] = new(HomeReadingKind.Value, "21.5", "°C", changed);

        // Act
        await owner.RefreshAsync("house");

        // Assert
        Assert.Equal(new HomeEntityState(HomeReadingKind.Value, "21.5", "°C", changed, HomeTestHost.Now, HomeSourceStatus.Fresh),
            Assert.Single(owner.Store.Entities).State);
        Assert.Contains((owner.User.Id, HomeChangeTopics.Entities("house")), host.Changes.Published);
    }

    [Fact]
    public async Task ARefreshReadsOnlyTheChosenEntities()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        host.Server.Entities.Add(new("light.hall", "Hall", "light", HomeEntitySensitivity.None));

        // Act
        await owner.RefreshAsync("house");

        // Assert
        Assert.Equal([Kitchen.EntityId], host.Server.Reads);
    }

    [Theory]
    [InlineData(HomeReadingKind.Value, "Work", HomeReadingKind.Unavailable)]
    [InlineData(HomeReadingKind.Home, null, HomeReadingKind.Home)]
    [InlineData(HomeReadingKind.Away, null, HomeReadingKind.Away)]
    public async Task APresenceEntityKeepsOnlyHomeAwayOrUnavailable(HomeReadingKind kind, string? value, HomeReadingKind saved)
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Alex);
        host.Server.Readings[Alex.EntityId] = new(kind, value, "zone", HomeTestHost.Now);

        // Act
        await owner.RefreshAsync("house");

        // Assert
        var state = Assert.Single(owner.Store.Entities).State!;
        Assert.Equal((saved, null, null, null), (state.Kind, state.Value, state.Unit, state.LastChanged));
    }

    [Fact]
    public async Task ACameraKeepsOnlyItsCleanedState()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Porch);
        host.Server.Readings[Porch.EntityId] = new(HomeReadingKind.Value, "recording\u0007", "fps", null);

        // Act
        await owner.RefreshAsync("house");

        // Assert
        var state = Assert.Single(owner.Store.Entities).State!;
        Assert.Equal(("recording", (string?)null), (state.Value, state.Unit));
    }

    [Fact]
    public async Task AnUnreachableServerKeepsTheLastReadingsAndFailsWithoutTheProviderMessage()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        host.Server.Readings[Kitchen.EntityId] = new(HomeReadingKind.Value, "21.5");
        await owner.RefreshAsync("house");
        host.Server.Failure = new HttpRequestException("secret response body");

        // Act
        var error = await Record.ExceptionAsync(() => owner.RefreshAsync("house"));

        // Assert
        var failed = Assert.IsType<JobFailedException>(error);
        Assert.DoesNotContain("secret", failed.Message);
        Assert.Null(failed.InnerException);
        var state = Assert.Single(owner.Store.Entities).State!;
        Assert.Equal(("21.5", HomeSourceStatus.Unavailable), (state.Value, state.Status));
    }

    [Fact]
    public async Task ARejectedTokenMarksTheAccountForReconnection()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        host.Server.Readings[Kitchen.EntityId] = new(HomeReadingKind.Value, "21.5");
        await owner.RefreshAsync("house");
        host.Server.Failure = new AccountProviderException(AccountProviderFailure.ReconnectRequired);

        // Act
        var error = await Record.ExceptionAsync(() => owner.RefreshAsync("house"));

        // Assert
        Assert.IsType<JobReconnectException>(error);
        Assert.Equal(HomeSourceStatus.Reconnect, Assert.Single(owner.Store.Entities).State!.Status);
    }

    [Fact]
    public async Task AnUnavailableProviderMarksTheSavedReadingsUnavailable()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        host.Server.Readings[Kitchen.EntityId] = new(HomeReadingKind.Value, "21.5");
        await owner.RefreshAsync("house");
        owner.RemoveProvider("house");

        // Act
        var error = await Record.ExceptionAsync(() => owner.RefreshAsync("house"));

        // Assert
        Assert.IsType<JobFailedException>(error);
        Assert.Equal(HomeSourceStatus.Unavailable, Assert.Single(owner.Store.Entities).State!.Status);
    }

    [Fact]
    public async Task AnAttemptThatLostItsLeaseDoesNotOverwriteNewerReadings()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        host.Server.Readings[Kitchen.EntityId] = new(HomeReadingKind.Value, "22");
        await owner.RefreshAsync("house");
        var expired = Guid.NewGuid();
        owner.Store.LostLeases.Add(expired);
        host.Server.Readings[Kitchen.EntityId] = new(HomeReadingKind.Value, "18");

        // Act
        var error = await Record.ExceptionAsync(() => owner.RefreshAsync("house", expired));

        // Assert
        Assert.IsType<OperationCanceledException>(error);
        Assert.Equal("22", Assert.Single(owner.Store.Entities).State!.Value);
    }

    [Fact]
    public async Task AnAttemptThatLostItsLeaseDoesNotMarkTheReadingsUnavailable()
    {
        // Arrange
        await using var host = HomeTestHost.Create();
        var owner = await AddAsync(host, Kitchen);
        host.Server.Readings[Kitchen.EntityId] = new(HomeReadingKind.Value, "22");
        await owner.RefreshAsync("house");
        var expired = Guid.NewGuid();
        owner.Store.LostLeases.Add(expired);
        host.Server.Failure = new HttpRequestException("offline");

        // Act
        var error = await Record.ExceptionAsync(() => owner.RefreshAsync("house", expired));

        // Assert
        Assert.IsType<OperationCanceledException>(error);
        Assert.Equal(HomeSourceStatus.Fresh, Assert.Single(owner.Store.Entities).State!.Status);
    }

    private static async Task<HomeTestHost.Owner> AddAsync(HomeTestHost host, HomeEntityInfo entity)
    {
        host.Server.Entities.Add(entity);
        var owner = await host.OpenAsync("house");
        Assert.Equal(HomeAddResult.Added, await owner.Home.AddAsync("house", entity.EntityId, true, default));
        return owner;
    }
}
