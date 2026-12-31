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
        var agenda = alice.CalendarAgenda;
        var otherAgenda = bob.CalendarAgenda;
        var scope = alice.CalendarAgentScope;
        var otherScope = bob.CalendarAgentScope;
        var observed = new TaskCompletionSource<CalendarAccount[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var notification = watch.RegisterChangeCallback(_ =>
        {
            try
            {
                var accounts = agenda.ReadAsync(default).GetAwaiter().GetResult();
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
        var firstSelectionResult = await agenda.ReadIncludedCalendarAsync(alias, "primary", default);
        var unknownSelection = await agenda.ReadIncludedCalendarAsync(alias, "unknown", default);
        var otherSelection = await otherAgenda.ReadIncludedCalendarAsync(alias, "primary", default);
        var otherOptions = await otherScope.ListAsync(default);
        var otherGrant = await otherScope.ResolveAsync(alias, "primary", default);
        var options = await scope.ListAsync(default);
        var firstGrantResult = await scope.ResolveAsync(alias, "primary", default);
        var removed = await agenda.SetIncludedAsync(alias, "primary", included: false, default);
        var excludedSelection = await agenda.ReadIncludedCalendarAsync(alias, "primary", default);
        var excludedGrant = await scope.ResolveAsync(alias, "primary", default);
        var excludedAccounts = await agenda.ReadAsync(default);
        var restored = await agenda.SetIncludedAsync(alias, "primary", included: true, default);
        var restoredSelection = await agenda.ReadIncludedCalendarAsync(alias, "primary", default);
        var restoredGrant = await scope.ResolveAsync(alias, "primary", default);
        await scheduler.RunOnceAsync(default);
        var ownerJobs = await alice.JobQueue.ListAsync(default);
        var otherJobs = await bob.JobQueue.ListAsync(default);

        // Assert
        Assert.Single(schedules);
        Assert.NotSame(agenda, otherAgenda);
        var job = Assert.Single(scheduled);
        Assert.Equal((CalendarJobs.Sync, alias), (job.Kind, job.ConnectionAlias));
        Assert.False(notifiedBeforeSync);
        Assert.True(notifiedAfterSync);
        Assert.False(otherNotified);
        var synced = Assert.Single(observedAccounts, account => account.Id == alias);
        Assert.NotNull(synced.SyncedAt);
        Assert.Equal("Primary", Assert.Single(synced.Included!.Calendars).Name);
        var firstSelection = Assert.IsType<CalendarReadSelection>(firstSelectionResult);
        Assert.Equal("Primary", firstSelection.Calendar.Name);
        Assert.Null(unknownSelection);
        Assert.Null(otherSelection);
        Assert.Empty(otherOptions);
        Assert.Null(otherGrant);
        Assert.Contains(options, option => option.Alias == alias && option.CalendarId == "primary");
        var firstGrant = Assert.IsType<CalendarAgentGrant>(firstGrantResult);
        Assert.Equal(firstSelection.Revision, firstGrant.SelectionRevision);
        Assert.True(removed);
        Assert.Null(excludedSelection);
        Assert.Null(excludedGrant);
        var excluded = Assert.Single(excludedAccounts, account => account.Id == alias);
        Assert.Single(excluded.Snapshot!.Calendars);
        Assert.Empty(excluded.Included!.Calendars);
        Assert.True(restored);
        var reIncluded = Assert.IsType<CalendarReadSelection>(restoredSelection);
        Assert.NotEqual(firstSelection.Revision, reIncluded.Revision);
        Assert.Equal(firstGrant with { SelectionRevision = reIncluded.Revision }, restoredGrant);
        Assert.Single(ownerJobs);
        Assert.Empty(otherJobs);
    }

    [PostgresTheory]
    [InlineData("transport")]
    [InlineData("unconfirmed")]
    [InlineData("rejected")]
    [InlineData("cancel")]
    [InlineData("expired")]
    public async Task CalendarApplyRequiresOneCurrentOwnedApprovalAndDoesNotRetryWrites(string stop)
    {
        // Arrange
        // Approval uses PostgreSQL time; start with a preview that has already expired there.
        await using var host = await CalendarHost.CreateAsync(postgres, stop == "expired" ? TimeSpan.FromMinutes(-16) : default);
        await using var alice = await host.OpenAsync("alice");
        await using var bob = await host.OpenAsync("bob");
        var dest = await host.ConnectAsync(alice, "destination");
        var source = await host.ConnectAsync(alice, "source");
        var jobs = alice.Jobs;
        var queue = alice.JobQueue;
        var request = new CalendarChangeRequest(new(dest, "dest"), new(2026, 8, 1), new(2026, 8, 15), new(source, "source"));
        var pending = await jobs.QueueAsync(CalendarPreview());

        var confirm = new TabWorkRequest("confirm", "Calendar", "Apply", Kind: CalendarJobKinds.ApplyCalendarChanges,
            PreviewJobId: Guid.Parse(pending.Id));
        using var cancellation = new CancellationTokenSource();
        var cancelled = false;
        var renewed = false;
        await using var db = host.Factory.CreateDbContext();

        // Act
        var premature = await Record.ExceptionAsync(() => jobs.QueueAsync(confirm));
        await host.RunAsync(Guid.Parse(pending.Id));
        var previewWrites = host.Provider.Writes.ToArray();
        var previewUsedSource = host.Provider.SawPreviewSource;
        var preview = await jobs.GetByIdAsync(pending.Id);
        var previewExpiry = host.Clock.GetUtcNow().AddMinutes(15);
        var wrongOwner = await Record.ExceptionAsync(() => bob.Jobs.QueueAsync(confirm));
        var wrongConnection = await Record.ExceptionAsync(() => jobs.QueueAsync(confirm with { ConnectionAlias = source }));
        var overriddenInput = await Record.ExceptionAsync(() => jobs.QueueAsync(confirm with { Input = request }));

        if (stop != "expired")
        {
            var accounts = alice.AccountStore(host.Provider.Kind.Id);
            await accounts.BumpCacheGenerationAsync(source, default);
        }
        var stale = await Record.ExceptionAsync(() => jobs.QueueAsync(confirm));
        if (stop == "expired")
        {
            host.Clock.Advance(TimeSpan.FromMinutes(16));
        }

        var fresh = await jobs.QueueAsync(CalendarPreview());
        await host.RunAsync(Guid.Parse(fresh.Id));
        confirm = confirm with { PreviewJobId = Guid.Parse(fresh.Id) };
        var apply = await queue.EnqueueAsync(confirm, replaySafe: true, default);
        var queuedSummaries = queue.ReadResult(apply)!.Summaries.ToArray();
        var duplicate = await Record.ExceptionAsync(() => jobs.QueueAsync(confirm with { Id = "again" }));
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
        var interruption = await Record.ExceptionAsync(() => host.RunAsync(apply.Id, ct: stop == "cancel" ? cancellation.Token : default));
        var finishedResult = await jobs.GetByIdAsync(apply.Id.ToString());
        var retry = await queue.RetryAsync(apply.Id, default);
        var next = await host.System.GetRequiredService<IJobClaimStore>().ClaimAsync(default);
        var saved = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM calendar.change_plans""").SingleAsync();
        var retentionPolicies = host.System.GetServices<IRetentionPolicy>().ToArray();
        await retentionPolicies.First().PruneAsync(host.Clock.GetUtcNow().AddMinutes(16), default);
        var retained = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM calendar.change_plans""").SingleAsync();

        // Assert
        Assert.IsType<CalendarChangeRejectedException>(premature);
        Assert.Empty(previewWrites);
        Assert.True(previewUsedSource);
        var previewResult = Assert.IsType<WorkItemProgress>(preview);
        Assert.Equal(previewExpiry, previewResult.CalendarPreviewExpires);
        Assert.Contains(previewResult.Summaries, step => step.Description == "2026-08-01 to 2026-08-15 UTC (end excluded).");
        Assert.IsType<CalendarChangeRejectedException>(wrongOwner);
        Assert.IsType<CalendarChangeRejectedException>(wrongConnection);
        Assert.IsType<CalendarChangeRejectedException>(overriddenInput);
        Assert.IsType<CalendarChangeRejectedException>(stale);
        Assert.False(apply.ReplaySafe);
        Assert.Equal(dest, apply.ConnectionAlias);
        Assert.All(queuedSummaries, step => Assert.Equal("Untouched", step.Value));
        Assert.IsType<CalendarChangeRejectedException>(duplicate);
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
        Assert.Equal(2, saved);
        Assert.Single(retentionPolicies);
        Assert.Equal(0, retained);

        TabWorkRequest CalendarPreview() => new(Guid.NewGuid().ToString("N"), "Calendar", "Preview", Kind: CalendarJobKinds.PreviewCalendarChanges,
            ConnectionAlias: dest) { Input = request };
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

    private static TabWorkRequest SyncRequest(string alias) =>
        new(Guid.NewGuid().ToString("N"), "Calendar", "Refresh", Kind: CalendarJobs.Sync, ConnectionAlias: alias);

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
