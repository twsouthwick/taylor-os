using TayOs.Accounts;
using TayOs.Services;
using Xunit;

namespace TayOs.Photos.Tests;

[Trait("Category", "Unit")]
public sealed class PhotoMemorySyncTests
{
    private const string Beach = "6f1c2f0e-2b7d-4b8e-9a3c-1d2e3f4a5b6c";
    private const string Lake = "0b5f7a90-6f0c-4f5b-8f1e-2c3d4e5f6a7b";

    [Fact]
    public async Task ASyncSavesTheMemoriesForTheOwnersDateAndPublishesTheChange()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.Memories.Add(new(2024, [new(Beach, "1QcSHQRnh493V4dI")]));

        // Act
        await owner.SyncAsync("immich");

        // Assert
        Assert.Equal([PhotosTestHost.Today], host.Server.Reads);
        var source = owner.Store.Find("immich")!;
        Assert.Equal((PhotosTestHost.Today, PhotosTestHost.Now, PhotoMemoryStatus.Fresh), (source.SyncedFor, source.SyncedAt, source.Status));
        Assert.Equal(new MemoryPhoto(Beach, "1QcSHQRnh493V4dI"), Assert.Single(Assert.Single(source.Memories).Photos));
        Assert.Contains((owner.User.Id, PhotosChangeTopics.Memories("immich")), host.Changes.Published);
    }

    [Fact]
    public async Task TheServerIsReadAtMostOnceADayAndAgainWhenTheOwnersDateChanges()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        await owner.SyncAsync("immich");
        host.Clock.Advance(TimeSpan.FromHours(5));
        await owner.SyncAsync("immich");

        // Act
        host.Clock.Advance(TimeSpan.FromHours(1));
        await owner.SyncAsync("immich");

        // Assert
        Assert.Equal([PhotosTestHost.Today, PhotosTestHost.Today.AddDays(1)], host.Server.Reads);
    }

    [Fact]
    public async Task TheOwnersDisplayTimeZoneDecidesWhichDayIsRead()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        owner.UseTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"));

        // Act
        await owner.SyncAsync("immich");

        // Assert
        Assert.Equal([PhotosTestHost.Today.AddDays(1)], host.Server.Reads);
    }

    [Fact]
    public async Task ASyncKeepsOnlyEarlierYearsWithValidPhotosWithinTheLimits()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.Memories.Add(new(2026, [new(Beach)]));
        host.Server.Memories.Add(new(2020, [new("has space"), new(Lake, "not base64!")]));
        host.Server.Memories.Add(new(2024, [.. Enumerable.Range(0, 6).Select(i => new MemoryPhoto($"{i:D8}-0000-4000-8000-000000000000"))]));
        host.Server.Memories.Add(new(2024, [new(Beach)]));

        // Act
        await owner.SyncAsync("immich");

        // Assert
        var memory = Assert.Single(owner.Store.Find("immich")!.Memories);
        Assert.Equal((2024, PhotoMemoryLimits.MaxPhotosPerYear), (memory.Year, memory.Photos.Count));
    }

    [Fact]
    public async Task ARejectedCredentialMarksTheAccountForReconnectionAndKeepsTheLastMemories()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.Memories.Add(new(2024, [new(Beach)]));
        await owner.SyncAsync("immich");
        host.Clock.Advance(TimeSpan.FromDays(1));
        host.Server.Failure = new AccountProviderException(AccountProviderFailure.ReconnectRequired);

        // Act
        var error = await Record.ExceptionAsync(() => owner.SyncAsync("immich"));

        // Assert
        Assert.IsType<JobReconnectException>(error);
        var source = owner.Store.Find("immich")!;
        Assert.Equal((PhotoMemoryStatus.Reconnect, PhotosTestHost.Today), (source.Status, source.SyncedFor));
        Assert.Single(source.Memories);
    }

    [Fact]
    public async Task AnUnreachableServerFailsWithoutItsResponseAndMarksTheMemoriesUnavailable()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        await owner.SyncAsync("immich");
        host.Clock.Advance(TimeSpan.FromDays(1));
        host.Server.Failure = new HttpRequestException("private response body");

        // Act
        var error = await Record.ExceptionAsync(() => owner.SyncAsync("immich"));

        // Assert
        var failure = Assert.IsType<JobFailedException>(error);
        Assert.DoesNotContain("private", failure.Message);
        Assert.Equal(PhotoMemoryStatus.Unavailable, owner.Store.Find("immich")!.Status);
    }

    [Fact]
    public async Task AThrottledReadIsNotRetriedUntilTheOwnersDateChanges()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.Failure = new AccountProviderException(AccountProviderFailure.Throttled);
        await Record.ExceptionAsync(() => owner.SyncAsync("immich"));
        host.Server.Failure = null;
        host.Clock.Advance(TimeSpan.FromHours(1));
        await owner.SyncAsync("immich");

        // Act
        host.Clock.Advance(TimeSpan.FromHours(5));
        await owner.SyncAsync("immich");

        // Assert
        Assert.Equal([PhotosTestHost.Today, PhotosTestHost.Today.AddDays(1)], host.Server.Reads);
        Assert.Equal(PhotosTestHost.Today.AddDays(1), owner.Store.Find("immich")!.SyncedFor);
    }

    [Fact]
    public async Task AnUnavailableServerIsReadAgainTheSameDaySixHoursAfterTheFailedAttempt()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Clock.Advance(TimeSpan.FromHours(7));
        host.Server.Memories.Add(new(2024, [new(Beach)]));
        host.Server.Failure = new AccountProviderException(AccountProviderFailure.Transient);
        await Record.ExceptionAsync(() => owner.SyncAsync("immich"));
        host.Server.Failure = null;
        host.Clock.Advance(TimeSpan.FromHours(6) - TimeSpan.FromMinutes(1));
        await owner.SyncAsync("immich");

        // Act
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await owner.SyncAsync("immich");

        // Assert
        Assert.Equal([PhotosTestHost.Today.AddDays(1), PhotosTestHost.Today.AddDays(1)], host.Server.Reads);
        var source = owner.Store.Find("immich")!;
        Assert.Equal((PhotosTestHost.Today.AddDays(1), PhotoMemoryStatus.Fresh), (source.SyncedFor, source.Status));
        Assert.Single(source.Memories);
    }

    [Fact]
    public async Task ASuccessfulReadIsNotRepeatedTheSameDayAfterARetry()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Clock.Advance(TimeSpan.FromHours(7));
        host.Server.Failure = new AccountProviderException(AccountProviderFailure.Transient);
        await Record.ExceptionAsync(() => owner.SyncAsync("immich"));
        host.Server.Failure = null;
        host.Clock.Advance(TimeSpan.FromHours(6));
        await owner.SyncAsync("immich");

        // Act
        host.Clock.Advance(TimeSpan.FromHours(6));
        await owner.SyncAsync("immich");

        // Assert
        Assert.Equal([PhotosTestHost.Today.AddDays(1), PhotosTestHost.Today.AddDays(1)], host.Server.Reads);
    }

    [Fact]
    public async Task AReconnectedAccountIsReadAgainTheSameDay()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.Failure = new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        await Record.ExceptionAsync(() => owner.SyncAsync("immich"));
        host.Server.Failure = null;
        owner.Reconnect("immich");

        // Act
        await owner.SyncAsync("immich");

        // Assert
        Assert.Equal([PhotosTestHost.Today, PhotosTestHost.Today], host.Server.Reads);
        Assert.Equal(PhotoMemoryStatus.Fresh, owner.Store.Find("immich")!.Status);
    }

    [Fact]
    public async Task ARevokedGrantIsNotRead()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        owner.RevokePhotos("immich");

        // Act
        var error = await Record.ExceptionAsync(() => owner.SyncAsync("immich"));

        // Assert
        Assert.IsType<JobFailedException>(error);
        Assert.Empty(host.Server.Reads);
        Assert.Null(owner.Store.Find("immich"));
    }
}
