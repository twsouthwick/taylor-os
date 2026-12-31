using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class CalendarModuleTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task ScheduledSyncUsesTheReadFeatureAndPublishesOnlyAfterTheAgendaIsSaved()
    {
        // Arrange
        await using var host = await CalendarHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        await using var bob = await host.OpenAsync("bob");
        var alias = await host.ConnectAsync(alice, "calendar");
        await host.ConnectAsync(alice, FakeCalendarProvider.NoCalendar);
        var watch = alice.Changes.Watch(CalendarTopics.Calendar(alias));
        var otherWatch = bob.Changes.Watch(CalendarTopics.Calendar(alias));
        var observed = new TaskCompletionSource<CalendarAccount[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var notification = watch.RegisterChangeCallback(_ =>
        {
            try
            {
                var accounts = alice.CalendarAgenda.ReadAsync(default).GetAwaiter().GetResult();
                observed.SetResult(accounts.ToArray());
            }
            catch (Exception error)
            {
                observed.SetException(error);
            }
        }, null);
        var schedules = host.Services.GetServices<AccountSyncSchedule>().ToArray();
        var scheduler = new AccountSyncScheduler(host.Services.GetRequiredService<IOwnerScopeFactory>(),
            host.Services.GetRequiredService<IAccountSyncDueConnections>(), [schedules.First()], host.Clock, Substitute.For<ITransientFailureDetector>(), NullLogger<AccountSyncScheduler>.Instance);

        // Act
        await scheduler.RunOnceAsync(default);
        var scheduled = await alice.JobQueue.ListAsync(default);
        var notifiedBeforeSync = watch.HasChanged;
        await host.RunAsync(scheduled.First().Id);
        var notifiedAfterSync = watch.HasChanged;
        var otherNotified = otherWatch.HasChanged;
        var observedAccounts = await observed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await scheduler.RunOnceAsync(default);
        var ownerJobs = await alice.JobQueue.ListAsync(default);
        var otherJobs = await bob.JobQueue.ListAsync(default);

        // Assert
        Assert.Single(schedules);
        var job = Assert.Single(scheduled);
        Assert.Equal((CalendarJobs.Sync, alias), (job.Kind, job.ConnectionAlias));
        Assert.False(notifiedBeforeSync);
        Assert.True(notifiedAfterSync);
        Assert.False(otherNotified);
        var synced = Assert.Single(observedAccounts, account => account.Id == alias);
        Assert.NotNull(synced.SyncedAt);
        Assert.Equal("Primary", Assert.Single(synced.Included!.Calendars).Name);
        Assert.Single(ownerJobs);
        Assert.Empty(otherJobs);
    }

    [PostgresTheory]
    [InlineData("current")]
    [InlineData("used")]
    [InlineData("pending")]
    [InlineData("owner")]
    [InlineData("connection")]
    [InlineData("input")]
    [InlineData("changed")]
    [InlineData("expired")]
    public async Task OnlyACurrentOwnedAndUnmodifiedCalendarPreviewCanBeApprovedOnce(string state)
    {
        // Arrange
        // Approval uses PostgreSQL time.
        await using var host = await CalendarHost.CreateAsync(postgres, state == "expired" ? TimeSpan.FromMinutes(-16) : default);
        await using var alice = await host.OpenAsync("alice");
        await using var bob = state == "owner" ? await host.OpenAsync("bob") : null;
        var dest = await host.ConnectAsync(alice, "destination");
        var source = await host.ConnectAsync(alice, "source");
        var request = PreviewRequest(dest, source);
        var pending = await alice.Jobs.QueueAsync(request);
        if (state != "pending")
            await host.RunAsync(Guid.Parse(pending.Id));
        if (state == "changed")
            await alice.AccountStore(host.Provider.Kind.Id).BumpCacheGenerationAsync(source, default);
        var confirm = ConfirmRequest(pending) with
        {
            Id = state == "used" ? "again" : "confirm",
            ConnectionAlias = state == "connection" ? source : null,
            Input = state == "input" ? request.Input : null
        };
        if (state == "used")
            await alice.JobQueue.EnqueueAsync(ConfirmRequest(pending), replaySafe: true, default);
        var queue = (bob ?? alice).JobQueue;

        // Act
        JobSnapshot? apply = null;
        var rejection = await Record.ExceptionAsync(async () =>
        {
            apply = await queue.EnqueueAsync(confirm, replaySafe: true, default);
        });

        // Assert
        if (state == "current")
        {
            Assert.Null(rejection);
            var queued = Assert.IsType<JobSnapshot>(apply);
            Assert.False(queued.ReplaySafe);
            Assert.Equal(dest, queued.ConnectionAlias);
            Assert.All(queue.ReadResult(queued)!.Summaries, step => Assert.Equal("Untouched", step.Value));
        }
        else
        {
            Assert.IsType<CalendarChangeRejectedException>(rejection);
            Assert.Null(apply);
        }
    }

    [PostgresTheory]
    [InlineData("transport")]
    [InlineData("unconfirmed")]
    [InlineData("rejected")]
    [InlineData("cancel")]
    [InlineData("expired")]
    public async Task AnInterruptedCalendarApplyPersistsItsPartialResultWithoutRetrying(string stop)
    {
        // Arrange
        await using var host = await CalendarHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        var dest = await host.ConnectAsync(alice, "destination");
        var source = await host.ConnectAsync(alice, "source");
        var jobs = alice.Jobs;
        var queue = alice.JobQueue;
        var preview = await SavePreviewAsync(host, alice, dest, source);
        var apply = await queue.EnqueueAsync(ConfirmRequest(preview), replaySafe: true, default);
        using var cancellation = new CancellationTokenSource();
        var cancelled = false;
        var renewed = false;
        host.Provider.AfterWrite = async change =>
        {
            if (stop == "cancel")
            {
                cancelled = await queue.CancelAsync(apply.Id, default);
                renewed = await host.System.GetRequiredService<IJobLeaseStore>().RenewAsync(await queue.GetAsync(apply.Id, default)
                    ?? throw new InvalidOperationException("The running job was not found."), default);
                cancellation.Cancel();
            }
            else if (stop == "expired")
            {
                host.Clock.Advance(TimeSpan.FromMinutes(15));
            }
            else if (change.Key == "second")
            {
                throw stop switch
                {
                    "unconfirmed" => new CalendarChangeFailureException("calendar_write_unconfirmed", "The write wasn't confirmed.",
                        CalendarChangeFailureKind.OutcomeUnconfirmed),
                    "rejected" => new CalendarChangeFailureException("calendar_stale_event", "An event changed."),
                    _ => new HttpRequestException("The provider may have applied the change.", null, HttpStatusCode.ServiceUnavailable)
                };
            }
        };

        // Act
        var interruption = await Record.ExceptionAsync(() => host.RunAsync(apply.Id, ct: stop == "cancel" ? cancellation.Token : default));
        var finishedResult = await jobs.GetByIdAsync(apply.Id.ToString());
        var retry = await queue.RetryAsync(apply.Id, default);
        var next = await host.System.GetRequiredService<IJobClaimStore>().ClaimAsync(default);

        // Assert
        if (stop == "cancel")
        {
            Assert.True(cancelled);
            Assert.True(renewed);
            Assert.IsAssignableFrom<OperationCanceledException>(interruption);
        }
        else
        {
            Assert.Null(interruption);
        }
        var finished = Assert.IsType<WorkItemProgress>(finishedResult);
        Assert.Equal(stop == "cancel" ? WorkItemStatus.Cancelled : WorkItemStatus.Failed, finished.Status);
        var second = stop switch { "cancel" => "Untouched", "expired" or "rejected" => "Failed", _ => "Outcome unconfirmed" };
        Assert.Equal(new[] { "Applied", second, "Untouched" }, finished.Summaries.Select(step => step.Value));
        Assert.Equal(stop is "cancel" or "expired" ? ["first"] : new[] { "first", "second" }, host.Provider.Writes);
        if (stop == "rejected")
        {
            Assert.Equal("An event changed.", finished.Message);
        }
        Assert.Null(retry);
        Assert.Null(next);
    }

    [PostgresFact]
    public async Task CalendarPreviewsSaveAnApprovalWindowWithoutWritingAndArePrunedAfterExpiry()
    {
        // Arrange
        await using var host = await CalendarHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        var dest = await host.ConnectAsync(alice, "destination");
        var source = await host.ConnectAsync(alice, "source");
        var pending = await alice.Jobs.QueueAsync(PreviewRequest(dest, source));
        var expectedExpiry = host.Clock.GetUtcNow().AddMinutes(15);
        await using var db = host.Factory.CreateDbContext();
        var retentionPolicies = host.System.GetServices<IRetentionPolicy>().ToArray();

        // Act
        await host.RunAsync(Guid.Parse(pending.Id));
        var savedPreview = await alice.Jobs.GetByIdAsync(pending.Id);
        await alice.AccountStore(host.Provider.Kind.Id).BumpCacheGenerationAsync(source, default);
        var approved = await SavePreviewAsync(host, alice, dest, source);
        await alice.JobQueue.EnqueueAsync(ConfirmRequest(approved), replaySafe: true, default);
        var saved = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM calendar.change_plans""").SingleAsync();
        await retentionPolicies.First().PruneAsync(host.Clock.GetUtcNow().AddMinutes(16), default);
        var retained = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM calendar.change_plans""").SingleAsync();

        // Assert
        Assert.Empty(host.Provider.Writes);
        Assert.True(host.Provider.SawPreviewSource);
        var preview = Assert.IsType<WorkItemProgress>(savedPreview);
        Assert.Equal(expectedExpiry, preview.CalendarPreviewExpires);
        Assert.Contains(preview.Summaries, step => step.Description == "2026-08-01 to 2026-08-15 UTC (end excluded).");
        Assert.Equal(2, saved);
        Assert.Single(retentionPolicies);
        Assert.Equal(0, retained);
    }

    private static TabWorkRequest PreviewRequest(string destination, string source) =>
        new(Guid.NewGuid().ToString("N"), "Calendar", "Preview", Kind: CalendarJobKinds.PreviewCalendarChanges,
            ConnectionAlias: destination)
        {
            Input = new CalendarChangeRequest(new(destination, "dest"), new(2026, 8, 1), new(2026, 8, 15), new(source, "source"))
        };

    private static TabWorkRequest ConfirmRequest(WorkItemProgress preview) =>
        new("confirm", "Calendar", "Apply", Kind: CalendarJobKinds.ApplyCalendarChanges, PreviewJobId: Guid.Parse(preview.Id));

    private static async Task<WorkItemProgress> SavePreviewAsync(CalendarHost host, ITayOsUser owner, string destination, string source)
    {
        var preview = await owner.Jobs.QueueAsync(PreviewRequest(destination, source));
        await host.RunAsync(Guid.Parse(preview.Id));
        return preview;
    }

    [PostgresFact]
    public async Task UnreadableApplyPayloadDoesNotBreakTheOwnersJobList()
    {
        // Arrange
        await using var host = await CalendarHost.CreateAsync(postgres);
        await using var owner = await host.OpenAsync("alice");
        var alias = await host.ConnectAsync(owner, "destination");
        var jobs = owner.Jobs;
        var preview = await jobs.QueueAsync(new("preview", "Calendar", "Preview", Kind: CalendarJobKinds.PreviewCalendarChanges,
            ConnectionAlias: alias)
        {
            Input = new CalendarChangeRequest(new(alias, "destination"), new(2026, 8, 1), new(2026, 8, 15))
        });
        await host.RunAsync(Guid.Parse(preview.Id));
        var apply = await owner.JobQueue.EnqueueAsync(new("apply", "Calendar", "Apply", Kind: CalendarJobKinds.ApplyCalendarChanges,
            PreviewJobId: Guid.Parse(preview.Id)), replaySafe: false, default);
        const string malformed = """{"Source":"Calendar","Title":"Apply","Input":"not a GUID"}""";
        await using var db = host.Factory.CreateDbContext();
        var corrupted = await db.Database.ExecuteSqlAsync(
            $"""UPDATE jobs.jobs SET "Payload" = CAST({malformed} AS jsonb) WHERE "Id" = {apply.Id}""");

        // Act
        var listed = await jobs.GetAllAsync();

        // Assert
        Assert.Equal(1, corrupted);
        Assert.Contains(listed, item => item.Id == preview.Id);
        var unreadable = Assert.Single(listed, item => item.Id == apply.Id.ToString());
        Assert.Null(unreadable.ConfirmedCalendarPreviewId);
        Assert.Contains("The saved job payload could not be read.", unreadable.Message);
    }

    private static IServiceProvider Services(ITayOsUser user) => ((IServiceScope)user).ServiceProvider;

    private sealed class FakeCalendarProvider : IAccountProvider, IFeatureProvider<IAccountFeatureContext>, ICalendarReadFeature,
        ICalendarWriteFeature
    {
        public const string NoCalendar = "no-calendar-feature";
        public AccountProviderKind Kind { get; } = new("fake-calendar", "Synthetic calendar");
        public Func<CalendarChange, Task>? AfterWrite { get; set; }
        public List<string> Writes { get; } = [];
        public bool SawPreviewSource { get; private set; }

        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.ProviderRow<SyntheticAccountRow>() is { } row && row.ProviderAccountId != NoCalendar)
            {
                context.Host.Features.Set<ICalendarReadFeature>(this);
                context.Host.Features.Set<ICalendarWriteFeature>(this);
            }
            return next();
        }

        public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
            Task.FromResult<ProviderCalendar[]>([new("primary", "Primary", [])]);

        public Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, ICalendarWriteFeature? source, CancellationToken ct)
        {
            SawPreviewSource |= source is not null;
            return Task.FromResult(new CalendarChangeSet("Destination", "Source",
                [new("first", "Add", "First", ""), new("second", "Add", "Second", ""), new("third", "Add", "Third", "")], []));
        }

        public async Task<string?> ApplyAsync(CalendarSelection destination, CalendarChange change, IReadOnlyDictionary<string, string> created,
            Func<CancellationToken, Task<IAsyncDisposable>> beforeWrite, CancellationToken ct)
        {
            await using var guard = await beforeWrite(ct);
            Writes.Add(change.Key);
            if (AfterWrite is not null)
            {
                await AfterWrite(change);
            }
            return change.Key;
        }
    }

    private sealed class CalendarHost(PostgresTestDatabase database, TimeSpan clockOffset) : IAsyncDisposable
    {
        internal FakeCalendarProvider Provider { get; } = new();

        internal FakeTimeProvider Clock { get; } = new(TimeProvider.System.GetUtcNow() + clockOffset);
        internal ServiceProvider Services { get; private set; } = null!;
        internal IDbContextFactory<TayOsDbContext> Factory { get; private set; } = null!;
        private AsyncServiceScope? _system;
        internal IServiceProvider System => _system?.ServiceProvider
            ?? throw new InvalidOperationException("The Calendar test host has not initialized its system scope.");

        internal static async Task<CalendarHost> CreateAsync(PostgresFixture postgres, TimeSpan clockOffset = default)
        {
            var host = new CalendarHost(await postgres.CreateEmptyAsync(), clockOffset);
            try
            {
                await host.InitializeAsync();
                return host;
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        private async Task InitializeAsync()
        {
            var builder = Host.CreateApplicationBuilder();
            builder.TayOs.AddCalendar().AddJobs().AddUserFeatures()
                .AddSystemDbContextFactory().AddJobStateStore().AddConnectedAccountState();
            var services = builder.Services;
            SyntheticAccountModel.Register(builder.TayOs);
            builder.TayOs.AddAccountProvider<FakeCalendarProvider, SyntheticAccountRow>(Provider.Kind,
                _ => AccountProviderConfiguration.NotConfigured(Provider.Kind));
            await using (var model = services.BuildServiceProvider())
            {
                Factory = database.CreateContextFactory(model.GetServices<IDbModelBuilderPlugin>());
            }
            await PostgresTestDatabase.ApplyMigrationsAsync(Factory, services);

            services.AddSingleton(Factory);
            services.AddOwnerChanges();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddSingleton<ProtectedCache>();
            services.AddHybridCache();
            services.AddSingleton<ISharedCache, SharedCache>();
            services.AddTaylorOsExecutionScopes();
            services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
            services.AddJobSystemStore();
            builder.TayOs.AddAccountFeatures().AddAccountBindingClients().UseFakeAccountLinks(optIn: false);
            services.AddSingleton<ConnectedAccountScopes>();
            services.AddSingleton(new ConnectedAccountSettings(builder.TayOs.AccountProviders, _ => null));
            services.AddKeyedScoped<IAccountProvider>(Provider.Kind.Id, (_, _) => Provider);
            services.AddHttpClient();
            Services = services.BuildServiceProvider(validateScopes: true);
            _system = await Services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        }

        internal async Task<IOpenTayOsUser> OpenAsync(string subject)
        {
            var owners = new AppUserStore(Factory, Clock);
            var id = await owners.ResolveAsync("https://sign-in.example.test", subject, null, default);
            return await OpenAsync(id);
        }

        private ValueTask<IOpenTayOsUser> OpenAsync(Guid owner) =>
            Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(owner));

        internal async Task<string> ConnectAsync(ITayOsUser user, string account)
        {
            var store = user.AccountConnections();
            Assert.Equal("connected", await store.SaveAsync(Provider.Kind.Id, null, new(account, account),
                new("synthetic-access", "synthetic-refresh", Clock.GetUtcNow().AddHours(1), "synthetic-client"), default,
                access: CalendarAccountAccess.Read));
            return Assert.Single(await store.LoadAllAsync(default), a => a.DisplayName == account).ConnectionId;
        }

        internal async Task RunAsync(Guid expected, CancellationToken ct = default)
        {
            var job = Assert.IsType<JobSnapshot>(await System.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
            Assert.Equal(expected, job.Id);
            var leases = System.GetRequiredService<IJobLeaseStore>();
            var entry = Assert.Single(Services.GetServices<JobRegistration>(), registration => registration.Kind == job.Kind);
            await using var user = await OpenAsync(job.OwnerId);
            try
            {
                var outcome = await entry.RunAsync(CalendarModuleTests.Services(user).GetRequiredService<IJobHandlerResolver>(), job.Payload,
                    new WorkerJobContext(job, user, entry.Connection, leases, null), ct);
                Assert.True(await leases.FinishAsync(job, outcome.Result.FailedSteps == 0 ? WorkItemStatus.Completed : WorkItemStatus.Failed,
                    outcome.Message, null, outcome.Result, TimeSpan.Zero, default));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Assert.True(await leases.FinishAsync(job, WorkItemStatus.Cancelled, "Cancelled.", null, null, TimeSpan.Zero, default,
                    requireCancellation: true));
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_system is { } system)
            {
                await system.DisposeAsync();
            }
            if (Services is not null)
            {
                await Services.DisposeAsync();
            }
            await database.DisposeAsync();
        }
    }
}
