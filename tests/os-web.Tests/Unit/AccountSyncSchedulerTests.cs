using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AccountSyncSchedulerTests
{
    // 09:07 is seven minutes into a 15-minute slot.
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 9, 7, 0, TimeSpan.Zero);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly AccountProviderKind Synthetic = new("synthetic", "Synthetic");

    [Fact]
    public async Task ATickQueuesOnlyDueAccountsWithTheSchedulesFeatureAsTheirOwner()
    {
        // Arrange
        var test = new Harness();
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        test.Due.Set(MailJobKinds.SyncInbox, alice, "mail");
        test.Due.Set(MailJobKinds.SyncInbox, alice, "calendar-only");
        test.Due.Set(MailJobKinds.SyncInbox, bob, "mail");
        var aliceJobs = test.Scopes.Add(alice, Accounts(Account("mail", typeof(IInboxChangesFeature)), Account("calendar-only")));
        var bobJobs = test.Scopes.Add(bob, Accounts(Account("mail")));
        await using var host = test.CreateHost();

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        var request = Assert.Single(aliceJobs.Jobs).Request;
        var slot = Start.UtcTicks / Interval.Ticks;
        Assert.Equal(($"account-sync:SyncInbox:mail:{slot}", "mail", "Scheduled Inbox sync", MailJobKinds.SyncInbox, "mail"),
            (request.Id, request.Source, request.Title, request.Kind, request.ConnectionAlias));
        Assert.Empty(bobJobs.Jobs);
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(8, false)]
    public async Task ARepeatedTickReusesTheRequestIdOnlyWithinTheSameSlot(int minutesLater, bool sameRequest)
    {
        // Arrange
        var test = new Harness();
        var owner = Guid.NewGuid();
        test.Due.Set(MailJobKinds.SyncInbox, owner, "mail");
        var jobs = test.Scopes.Add(owner, Accounts(Account("mail", typeof(IInboxChangesFeature))));
        await using var host = test.CreateHost();
        var schedule = host.Services.GetRequiredService<IScheduledWork>();
        await schedule.RunOnceAsync(default);
        test.Time.Advance(TimeSpan.FromMinutes(minutesLater));

        // Act
        await schedule.RunOnceAsync(default);

        // Assert
        Assert.Equal(2, jobs.Jobs.Count);
        Assert.Equal(sameRequest, jobs.Jobs[0].Request.Id == jobs.Jobs[1].Request.Id);
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(14, false)]
    public async Task AnAccountIsDueOnlyOnceItsLastSyncIsAnIntervalOld(int minutesAgo, bool due)
    {
        // Arrange
        var test = new Harness();
        var owner = Guid.NewGuid();
        test.Due.Set(MailJobKinds.SyncInbox, owner, "mail", Start - TimeSpan.FromMinutes(minutesAgo));
        var jobs = test.Scopes.Add(owner, Accounts(Account("mail", typeof(IInboxChangesFeature))));
        await using var host = test.CreateHost();

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Equal(due ? 1 : 0, jobs.Jobs.Count);
    }

    [Fact]
    public async Task RemovedOwnersAndRemovedOrRejectedAccountsDoNotStopTheOtherAccounts()
    {
        // Arrange
        var test = new Harness();
        var (alice, bob, removedOwner) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        foreach (var (owner, alias) in new[] { (alice, "rejected"), (alice, "removed"), (alice, "second"), (bob, "mail"), (removedOwner, "mail") })
            test.Due.Set(MailJobKinds.SyncInbox, owner, alias);
        var aliceJobs = test.Scopes.Add(alice, features =>
        {
            Accounts(Account("rejected", typeof(IInboxChangesFeature)), Account("removed", typeof(IInboxChangesFeature)),
                Account("second", typeof(IInboxChangesFeature)))(features);
            // The account is removed after it was listed, and admission rejects another.
            var refresh = Substitute.For<IUserAccountRefresh>();
            refresh.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                features.RemoveKeyed<IConnectedAccount>("removed");
                return Task.CompletedTask;
            });
            features.Set(refresh);
            features.Set<IAgentOrchestratorService>(new RejectingJobs(features.Get<IAgentOrchestratorService>()!, "rejected"));
        });
        var bobJobs = test.Scopes.Add(bob, Accounts(Account("mail", typeof(IInboxChangesFeature))));
        await using var host = test.CreateHost();

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Equal("second", Assert.Single(aliceJobs.Jobs).Request.ConnectionAlias);
        Assert.Equal("mail", Assert.Single(bobJobs.Jobs).Request.ConnectionAlias);
    }

    [Fact]
    public async Task ATransientFailureInOneScheduleDoesNotStopTheOtherSchedules()
    {
        // Arrange
        var test = new Harness();
        var owner = Guid.NewGuid();
        test.Due.Set(MailJobKinds.SyncInbox, owner, "account");
        test.Due.Set(CalendarJobKinds.SyncCalendar, owner, "account");
        test.Due.Fail(MailJobKinds.SyncInbox, new TimeoutException("Synthetic transient failure."));
        var jobs = test.Scopes.Add(owner, Accounts(Account("account", typeof(IInboxChangesFeature), typeof(ICalendarReadFeature))));
        await using var host = test.CreateHost(tayOs => tayOs
            .AddAccountSync<IInboxChangesFeature>(MailJobKinds.SyncInbox, Interval, "mail", "Scheduled Inbox sync")
            .AddAccountSync<ICalendarReadFeature>(CalendarJobKinds.SyncCalendar, Interval, "calendar", "Scheduled calendar sync"));

        // Act
        await host.Services.GetRequiredService<IScheduledWork>().RunOnceAsync(default);

        // Assert
        Assert.Equal(CalendarJobKinds.SyncCalendar, Assert.Single(jobs.Jobs).Request.Kind);
    }

    [Fact]
    public void InboxSyncRegistersItsScheduleByDefault()
    {
        // Arrange

        // Act
        var services = AddMail();

        // Assert
        var schedule = Assert.Single(services.Select(d => d.ImplementationInstance).OfType<AccountSyncSchedule>());
        Assert.Equal((MailJobKinds.SyncInbox, typeof(IInboxChangesFeature)), (schedule.Kind, schedule.Feature));
    }

    [Fact]
    public void InboxSyncRegistersNoScheduleWhenDisabled()
    {
        // Arrange

        // Act
        var services = AddMail(("InboxSync:ScheduleEnabled", "false"));

        // Assert
        Assert.DoesNotContain(services, d => d.ImplementationInstance is AccountSyncSchedule);
    }

    [Fact]
    public void InboxSyncRejectsIntervalsUnderAMinute()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => AddMail(("InboxSync:Interval", "00:00:30")));
    }

    private static IServiceCollection AddMail(params (string, string?)[] settings)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration.AddInMemoryCollection(settings.Select(s => KeyValuePair.Create(s.Item1, s.Item2)));
        builder.TayOs.AddMail();
        return builder.Services;
    }

    private static IConnectedAccount Account(string alias, params Type[] bound)
    {
        var features = new FeatureCollection();
        foreach (var feature in bound)
            features[feature] = Substitute.For([feature], []);
        return new TestAccount(alias, features);
    }

    private static Action<IFeatureCollection> Accounts(params IConnectedAccount[] accounts) => features =>
    {
        foreach (var account in accounts)
            features.SetKeyed(account.Alias, account);
    };

    private sealed record TestAccount(string Alias, IFeatureCollection Features) : IConnectedAccount
    {
        public AccountProviderKind Provider => Synthetic;
        public string DisplayName => Alias;
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class RejectingJobs(IAgentOrchestratorService inner, string alias) : IAgentOrchestratorService
    {
        public Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default) =>
            request.ConnectionAlias == alias
                ? throw new InvalidOperationException("The selected connection does not belong to this owner.")
                : inner.QueueAsync(request, cancellationToken);

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
            inner.GetAllAsync(cancellationToken);

        public Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default) =>
            inner.GetByIdAsync(workItemId, cancellationToken);

        public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default) =>
            inner.CancelAsync(workItemId, cancellationToken);

        public Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default) =>
            inner.RetryAsync(workItemId, cancellationToken);
    }

    private sealed class Harness
    {
        public FakeTimeProvider Time { get; } = new(Start);
        public InMemoryAccountSyncDueConnections Due { get; } = new();
        public InMemoryOwnerScopes Scopes { get; }

        public Harness() => Scopes = new(Time);

        public TayOsTestHost CreateHost(Action<ITayOsBuilder>? schedules = null)
        {
            var failures = Substitute.For<ITransientFailureDetector>();
            failures.IsTransient(Arg.Any<Exception>()).Returns(true);
            return new TayOsTestHost()
                .With<TimeProvider>(Time)
                .With<IOwnerScopeFactory>(Scopes)
                .With<IAccountSyncDueConnections>(Due)
                .With(failures)
                .Configure(tayOs =>
                {
                    tayOs.AddJobs();
                    (schedules ?? (builder => builder.AddAccountSync<IInboxChangesFeature>(MailJobKinds.SyncInbox, Interval, "mail",
                        "Scheduled Inbox sync")))(tayOs);
                });
        }
    }
}
