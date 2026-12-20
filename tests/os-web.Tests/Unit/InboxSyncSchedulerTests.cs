using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class InboxSyncSchedulerTests : IDisposable
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 17, 9, 7, 0, TimeSpan.Zero));
    private readonly IInboxSyncScheduleStore _schedule = Substitute.For<IInboxSyncScheduleStore>();
    private readonly IAgentOrchestratorService _orchestrator = Substitute.For<IAgentOrchestratorService>();
    private readonly ServiceProvider _services;

    public InboxSyncSchedulerTests()
    {
        var services = new ServiceCollection().AddSingleton(_schedule).AddSingleton(_orchestrator);
        services.AddTaylorOsExecutionScopes();
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public async Task DueConnectionsAreQueuedOncePerIntervalSlotWithoutReadingMail()
    {
        _schedule.ListDueAsync(default, default).ReturnsForAnyArgs([(TestUsers.Identity(Alice), "alice-gmail"), (TestUsers.Identity(Bob), "bob-outlook")]);
        var scheduler = Scheduler();

        Assert.Equal(2, await scheduler.EnqueueDueAsync(default));

        await _schedule.Received(1).ListDueAsync(_time.GetUtcNow() - TimeSpan.FromMinutes(15), Arg.Any<CancellationToken>());
        var slot = _time.GetUtcNow().UtcTicks / TimeSpan.FromMinutes(15).Ticks;
        await _orchestrator.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(r => r.Kind == MailJobKinds.SyncInbox
            && r.ConnectionAlias == "alice-gmail" && r.Id == $"inbox-sync:alice-gmail:{slot}"), Arg.Any<CancellationToken>());
        await _orchestrator.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(r => r.ConnectionAlias == "bob-outlook"),
            Arg.Any<CancellationToken>());

        // Within the same slot the request ID repeats, so the queue deduplicates a second pass.
        _time.Advance(TimeSpan.FromMinutes(7));
        await scheduler.EnqueueDueAsync(default);
        await _orchestrator.Received(2).QueueAsync(Arg.Is<TabWorkRequest>(r => r.Id == $"inbox-sync:alice-gmail:{slot}"),
            Arg.Any<CancellationToken>());
        _time.Advance(TimeSpan.FromMinutes(1));
        await scheduler.EnqueueDueAsync(default);
        await _orchestrator.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(r => r.Id == $"inbox-sync:alice-gmail:{slot + 1}"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AConnectionRemovedAfterItWasListedIsSkipped()
    {
        _schedule.ListDueAsync(default, default).ReturnsForAnyArgs([(TestUsers.Identity(Alice), "removed"), (TestUsers.Identity(Bob), "bob-outlook")]);
        _orchestrator.QueueAsync(Arg.Is<TabWorkRequest>(request => request.ConnectionAlias == "removed"), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The selected connection does not belong to this owner."));

        Assert.Equal(1, await Scheduler().EnqueueDueAsync(default));
    }

    [Fact]
    public async Task EachNewCalendarConnectionGetsOneFirstRefreshAndRemovedOnesAreSkipped()
    {
        var revision = Guid.NewGuid();
        _schedule.ListFirstCalendarSyncsAsync(default).ReturnsForAnyArgs([(TestUsers.Identity(Alice), "removed", Guid.NewGuid()), (TestUsers.Identity(Bob), "bob-outlook", revision)]);
        _orchestrator.QueueAsync(Arg.Is<TabWorkRequest>(request => request.ConnectionAlias == "removed"), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The selected connection does not belong to this owner."));

        Assert.Equal(1, await Scheduler().EnqueueFirstCalendarSyncsAsync(default));

        await _orchestrator.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(r => r.Kind == CalendarJobKinds.SyncCalendar
            && r.ConnectionAlias == "bob-outlook" && r.Id == $"calendar-first-sync:bob-outlook:{revision:N}"
            && r == JobAdmission.FirstCalendarSync("bob-outlook", revision)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheBackgroundLoopRunsImmediatelyThenEveryMinuteAndSurvivesTransientFailures()
    {
        var calls = new SemaphoreSlim(0);
        var attempts = 0;
        _schedule.ListDueAsync(default, default).ReturnsForAnyArgs(_ =>
        {
            calls.Release();
            return ++attempts == 1
                ? throw new NpgsqlException("Simulated transient failure.", new TimeoutException())
                : Task.FromResult<IReadOnlyList<(TayOsUser, string)>>([]);
        });
        using var scheduler = Scheduler();

        await scheduler.StartAsync(default);
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(10)));
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(await calls.WaitAsync(TimeSpan.FromMilliseconds(100)));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(10)));
        await scheduler.StopAsync(default);

        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task ADisabledScheduleNeverListsConnections()
    {
        using var scheduler = Scheduler(new InboxSyncOptions { ScheduleEnabled = false });

        await scheduler.StartAsync(default);
        await scheduler.StopAsync(default);

        await _schedule.DidNotReceiveWithAnyArgs().ListDueAsync(default, default);
    }

    private InboxSyncScheduler Scheduler(InboxSyncOptions? options = null) =>
        new(_services.GetRequiredService<IServiceScopeFactory>(), Options.Create(options ?? new InboxSyncOptions()),
            _time, NullLogger<InboxSyncScheduler>.Instance);
}
