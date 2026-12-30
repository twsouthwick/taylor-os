using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.News.Tests;

[Trait("Category", "Unit")]
public sealed class NewsRefreshScheduleTests
{
    // Midnight is on a 15-minute schedule slot boundary.
    private static readonly DateTimeOffset Midnight = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    [Fact]
    public async Task ATickQueuesAScheduledRefreshForEachDueOwnerOnly()
    {
        // Arrange
        var test = new Harness();
        var (never, stale, recent) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        test.DueOwners.Set(never);
        test.DueOwners.Set(stale, Midnight - Interval - TimeSpan.FromMinutes(1));
        test.DueOwners.Set(recent, Midnight - TimeSpan.FromMinutes(5));
        var queues = new[] { never, stale, recent }.ToDictionary(owner => owner, test.Scopes.Add);
        await using var host = test.CreateHost();

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        var queued = new[] { never, stale }.Select(owner => Assert.Single(queues[owner].Jobs).Request).ToArray();
        Assert.All(queued, request =>
        {
            Assert.Equal(NewsJobKinds.RefreshNews, request.Kind);
            Assert.Equal((NewsRefreshRequest.Source, NewsRefreshRequest.Title), (request.Source, request.Title));
            Assert.Equal(Midnight - Interval, request.ScheduledDueBeforeUtc);
            Assert.StartsWith("scheduled-news:", request.Id, StringComparison.Ordinal);
        });
        Assert.Equal(queued[0].Id, queued[1].Id);
        Assert.Empty(queues[recent].Jobs);
    }

    [Theory]
    [InlineData(14, true)]
    [InlineData(15, false)]
    public async Task ARepeatedTickReusesTheRequestIdOnlyWithinTheSameSlot(int minutesLater, bool sameRequest)
    {
        // Arrange
        var test = new Harness();
        var owner = Guid.NewGuid();
        test.DueOwners.Set(owner);
        var queue = test.Scopes.Add(owner);
        await using var host = test.CreateHost();
        var schedule = host.Services.GetRequiredService<IScheduledWork>();
        await schedule.RunOnceAsync(default);
        test.Time.Advance(TimeSpan.FromMinutes(minutesLater));

        // Act
        await schedule.RunOnceAsync(default);

        // Assert
        Assert.Equal(2, queue.Jobs.Count);
        Assert.Equal(sameRequest, queue.Jobs[0].Request.Id == queue.Jobs[1].Request.Id);
        Assert.Equal(test.Time.GetUtcNow() - Interval, queue.Jobs[1].Request.ScheduledDueBeforeUtc);
    }

    [Fact]
    public async Task AnOwnerRemovedBeforeItsRefreshIsQueuedIsSkippedAndOtherOwnersAreStillQueued()
    {
        // Arrange
        var test = new Harness();
        var (removed, present) = (Guid.NewGuid(), Guid.NewGuid());
        test.DueOwners.Set(removed);
        test.DueOwners.Set(present);
        var queue = test.Scopes.Add(present);
        await using var host = test.CreateHost();

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Equal(NewsJobKinds.RefreshNews, Assert.Single(queue.Jobs).Request.Kind);
    }

    [Fact]
    public async Task AddingNewsTwiceKeepsASingleRefreshSchedule()
    {
        // Arrange
        var test = new Harness();
        var owner = Guid.NewGuid();
        test.DueOwners.Set(owner);
        var queue = test.Scopes.Add(owner);
        await using var host = test.CreateHost(tayOs => AddNews(AddNews(tayOs)));

        // Act
        foreach (var schedule in host.Services.GetServices<IScheduledWork>())
            await schedule.RunOnceAsync(default);

        // Assert
        Assert.Single(queue.Jobs);
    }

    private sealed class Harness
    {
        public FakeTimeProvider Time { get; } = new(Midnight);
        public InMemoryNewsRefreshDueOwners DueOwners { get; } = new();
        public InMemoryOwnerScopes Scopes { get; }

        public Harness() => Scopes = new(Time);

        public TayOsTestHost CreateHost(Action<ITayOsBuilder>? configure = null) => new TayOsTestHost()
            .With<TimeProvider>(Time)
            .With<IOwnerScopeFactory>(Scopes)
            .With<INewsRefreshDueOwners>(DueOwners)
            .With(Substitute.For<ITransientFailureDetector>())
            .Configure(configure ?? (tayOs => AddNews(tayOs)));
    }

    // This project still compiles News's source and also gets TayOs.News.dll through os-web, so the extension call is
    // ambiguous. Call it on the type until the compiled-in source is removed.
#pragma warning disable CS0436
    private static ITayOsBuilder AddNews(ITayOsBuilder tayOs) => NewsModule.AddNews(tayOs);
#pragma warning restore CS0436
}
