using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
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
public sealed class AccountSyncSchedulerTests : IDisposable
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly AccountSyncSchedule Inbox =
        new(MailJobKinds.SyncInbox, typeof(IInboxChangesFeature), TimeSpan.FromMinutes(15)) { Source = "mail", Title = "Scheduled Inbox sync" };
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 17, 9, 7, 0, TimeSpan.Zero));
    private readonly IAccountSyncScheduleStore _store = Substitute.For<IAccountSyncScheduleStore>();
    private readonly Dictionary<Guid, IAgentOrchestratorService> _orchestrators = new()
    {
        [Alice] = Substitute.For<IAgentOrchestratorService>(),
        [Bob] = Substitute.For<IAgentOrchestratorService>(),
    };
    // Each owner's accounts, by alias, with the features each binds. Aliases repeat across owners on purpose.
    private readonly Dictionary<Guid, Dictionary<string, Type[]>> _accounts = new()
    {
        [Alice] = new() { ["mail"] = [typeof(IInboxChangesFeature)], ["calendar-only"] = [] },
        [Bob] = new() { ["mail"] = [] },
    };
    private readonly ServiceProvider _services;

    public AccountSyncSchedulerTests()
    {
        var services = new ServiceCollection().AddSingleton(_store);
        services.AddTaylorOsExecutionScopes();
        services.AddScoped(sp => _orchestrators[sp.GetRequiredService<ICurrentUser>().User.Id]);
        services.AddScoped<IUserAccounts>(sp => new Accounts(_accounts[sp.GetRequiredService<ICurrentUser>().User.Id]));
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public async Task OnlyDueAccountsWithTheFeatureAreQueuedInTheirOwnersScopeOncePerSlot()
    {
        _store.ListDueAsync(default, default, default).ReturnsForAnyArgs(
            [(Alice, "mail"), (Alice, "calendar-only"), (Bob, "mail")]);
        var scheduler = Scheduler(Inbox);

        Assert.Equal(1, await scheduler.EnqueueDueAsync(Inbox, default));

        await _store.Received(1).ListDueAsync(MailJobKinds.SyncInbox, _time.GetUtcNow() - Inbox.Interval, Arg.Any<CancellationToken>());
        var slot = _time.GetUtcNow().UtcTicks / Inbox.Interval.Ticks;
        await _orchestrators[Alice].Received(1).QueueAsync(Arg.Is<TabWorkRequest>(r => r.Kind == MailJobKinds.SyncInbox
            && r.ConnectionAlias == "mail" && r.Id == $"account-sync:SyncInbox:mail:{slot}" && r.Source == "mail"
            && r.Title == "Scheduled Inbox sync"), Arg.Any<CancellationToken>());
        await _orchestrators[Alice].DidNotReceive().QueueAsync(Arg.Is<TabWorkRequest>(r => r.ConnectionAlias == "calendar-only"),
            Arg.Any<CancellationToken>());
        await _orchestrators[Bob].DidNotReceiveWithAnyArgs().QueueAsync(default!, default);

        // Within the same slot the request ID repeats, so the queue deduplicates a second pass.
        _time.Advance(TimeSpan.FromMinutes(7));
        await scheduler.EnqueueDueAsync(Inbox, default);
        await _orchestrators[Alice].Received(2).QueueAsync(Arg.Is<TabWorkRequest>(r => r.Id == $"account-sync:SyncInbox:mail:{slot}"),
            Arg.Any<CancellationToken>());
        _time.Advance(TimeSpan.FromMinutes(1));
        await scheduler.EnqueueDueAsync(Inbox, default);
        await _orchestrators[Alice].Received(1).QueueAsync(Arg.Is<TabWorkRequest>(r => r.Id == $"account-sync:SyncInbox:mail:{slot + 1}"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnAccountRemovedAfterItWasListedIsSkipped()
    {
        _accounts[Bob]["mail"] = [typeof(IInboxChangesFeature)];
        _store.ListDueAsync(default, default, default).ReturnsForAnyArgs(
            [(Alice, "removed"), (Alice, "mail"), (Bob, "mail")]);
        _orchestrators[Alice].QueueAsync(Arg.Is<TabWorkRequest>(request => request.ConnectionAlias == "mail"), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("The selected connection does not belong to this owner."));

        Assert.Equal(1, await Scheduler(Inbox).EnqueueDueAsync(Inbox, default));
        await _orchestrators[Bob].Received(1).QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheBackgroundLoopRunsEverySchedulePerMinuteAndSurvivesTransientFailures()
    {
        var calendar = new AccountSyncSchedule(CalendarJobKinds.SyncCalendar, typeof(ICalendarReadFeature), TimeSpan.FromMinutes(5));
        var calls = new SemaphoreSlim(0);
        var kinds = new List<JobKind>();
        _store.ListDueAsync(default, default, default).ReturnsForAnyArgs(call =>
        {
            lock (kinds)
            {
                kinds.Add(call.Arg<JobKind>());
            }
            calls.Release();
            return kinds.Count == 1
                ? throw new NpgsqlException("Simulated transient failure.", new TimeoutException())
                : Task.FromResult<IReadOnlyList<(Guid, string)>>([]);
        });
        using var scheduler = Scheduler(Inbox, calendar);

        await scheduler.StartAsync(default);
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(10)));
        _time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(await calls.WaitAsync(TimeSpan.FromMilliseconds(100)));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await calls.WaitAsync(TimeSpan.FromSeconds(10)));
        await scheduler.StopAsync(default);

        Assert.Equal([MailJobKinds.SyncInbox, CalendarJobKinds.SyncCalendar, MailJobKinds.SyncInbox, CalendarJobKinds.SyncCalendar], kinds);
    }

    [Fact]
    public void InboxSyncRegistersItsScheduleOnlyWhenEnabledAndRejectsIntervalsUnderAMinute()
    {
        static IServiceCollection Add(params (string, string?)[] settings)
        {
            var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(null);
            builder.Configuration.AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Item1, s.Item2)));
            builder.TayOs.AddMail();
            return builder.Services;
        }

        var schedule = Assert.Single(Add().Select(d => d.ImplementationInstance).OfType<AccountSyncSchedule>());
        Assert.Equal((MailJobKinds.SyncInbox, typeof(IInboxChangesFeature)), (schedule.Kind, schedule.Feature));
        Assert.DoesNotContain(Add(("InboxSync:ScheduleEnabled", "false")), d => d.ImplementationInstance is AccountSyncSchedule);
        Assert.Throws<InvalidOperationException>(() => Add(("InboxSync:Interval", "00:00:30")));
    }

    private AccountSyncScheduler Scheduler(params AccountSyncSchedule[] schedules) =>
        new(_services.GetRequiredService<IOwnerScopeFactory>(), schedules, _time,
            TransientFailures(), NullLogger<AccountSyncScheduler>.Instance);

    private static ITransientFailureDetector TransientFailures()
    {
        var failures = Substitute.For<ITransientFailureDetector>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(true);
        return failures;
    }

    private sealed class Accounts(Dictionary<string, Type[]> accounts) : IUserAccounts
    {
        public Task<IReadOnlyList<ConnectedAccountSummary>> ListAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<IConnectedAccount?> GetAsync(string alias, CancellationToken ct)
        {
            if (!accounts.TryGetValue(alias, out var bound))
            {
                return Task.FromResult<IConnectedAccount?>(null);
            }
            var features = new FeatureCollection();
            foreach (var feature in bound)
            {
                features[feature] = Substitute.For([feature], []);
            }
            return Task.FromResult<IConnectedAccount?>(new TayOs.Services.ConnectedAccount(alias, TestAccountProviders.Settings().Kind(ConnectedAccountProviders.Graph)!, alias,
                new ReadOnlyFeatureCollection(features), new CancellationChangeToken(CancellationToken.None)));
        }
    }
}
