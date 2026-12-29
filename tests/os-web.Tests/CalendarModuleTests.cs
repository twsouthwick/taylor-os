using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
        await using var host = await CalendarHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        await using var bob = await host.OpenAsync("bob");
        var alias = await host.ConnectAsync(alice, "calendar");
        await host.ConnectAsync(alice, FakeCalendarProvider.NoCalendar);
        var watch = alice.Changes.Watch(CalendarTopics.Calendar(alias));
        var otherWatch = bob.Changes.Watch(CalendarTopics.Calendar(alias));
        var agenda = alice.CalendarAgenda;
        Assert.NotSame(agenda, bob.CalendarAgenda);
        var observed = new TaskCompletionSource<CalendarAccount>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var notification = watch.RegisterChangeCallback(_ =>
        {
            try
            {
                var accounts = agenda.ReadAsync(default).GetAwaiter().GetResult();
                observed.SetResult(Assert.Single(accounts, account => account.Id == alias));
            }
            catch (Exception error)
            {
                observed.SetException(error);
            }
        }, null);
        var schedule = Assert.Single(host.Services.GetServices<AccountSyncSchedule>());
        var scheduler = new AccountSyncScheduler(host.Services.GetRequiredService<IOwnerScopeFactory>(), [schedule],
            host.Clock, Substitute.For<ITransientFailureDetector>(), NullLogger<AccountSyncScheduler>.Instance);

        Assert.Equal(1, await scheduler.EnqueueDueAsync(schedule, default));
        var job = Assert.Single(await alice.JobQueue.ListAsync(default));
        Assert.Equal((CalendarJobs.Sync, alias), (job.Kind, job.ConnectionAlias));
        Assert.False(watch.HasChanged);
        await host.RunAsync(job.Id);

        Assert.True(watch.HasChanged);
        Assert.False(otherWatch.HasChanged);
        var synced = await observed.Task;
        Assert.NotNull(synced.SyncedAt);
        Assert.Equal("Primary", Assert.Single(synced.Included!.Calendars).Name);
        var firstSelection = Assert.IsType<CalendarReadSelection>(await agenda.ReadIncludedCalendarAsync(alias, "primary", default));
        Assert.Equal("Primary", firstSelection.Calendar.Name);
        Assert.Null(await agenda.ReadIncludedCalendarAsync(alias, "unknown", default));
        Assert.Null(await bob.CalendarAgenda.ReadIncludedCalendarAsync(alias, "primary", default));
        var scope = alice.CalendarAgentScope;
        Assert.Empty(await bob.CalendarAgentScope.ListAsync(default));
        Assert.Null(await bob.CalendarAgentScope.ResolveAsync(alias, "primary", default));
        Assert.Contains(await scope.ListAsync(default), option => option.Alias == alias && option.CalendarId == "primary");
        var firstGrant = Assert.IsType<CalendarAgentGrant>(await scope.ResolveAsync(alias, "primary", default));
        Assert.Equal(firstSelection.Revision, firstGrant.SelectionRevision);
        Assert.True(await agenda.SetIncludedAsync(alias, "primary", included: false, default));
        Assert.Null(await agenda.ReadIncludedCalendarAsync(alias, "primary", default));
        Assert.Null(await scope.ResolveAsync(alias, "primary", default));
        var excluded = Assert.Single(await agenda.ReadAsync(default), account => account.Id == alias);
        Assert.Single(excluded.Snapshot!.Calendars);
        Assert.Empty(excluded.Included!.Calendars);
        Assert.True(await agenda.SetIncludedAsync(alias, "primary", included: true, default));
        var reIncluded = Assert.IsType<CalendarReadSelection>(await agenda.ReadIncludedCalendarAsync(alias, "primary", default));
        Assert.NotEqual(firstSelection.Revision, reIncluded.Revision);
        Assert.Equal(firstGrant with { SelectionRevision = reIncluded.Revision }, await scope.ResolveAsync(alias, "primary", default));
        Assert.Equal(0, await scheduler.EnqueueDueAsync(schedule, default));
    }

    [PostgresTheory]
    [InlineData("throttle", "calendar_throttled", typeof(TransientJobException))]
    [InlineData("offline", "calendar_unavailable", typeof(TransientJobException))]
    [InlineData("unreadable", "calendar_unreadable", typeof(JobFailedException))]
    [InlineData("continuation", "calendar_unreadable", typeof(JobFailedException))]
    public async Task FailedReadsKeepTheEncryptedAgendaAndOnlyLogApplicationDiagnostics(
        string fault, string expectedCode, Type expectedType)
    {
        await using var host = await CalendarHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        var alias = await host.ConnectAsync(alice, "calendar");
        var agenda = alice.CalendarAgenda;
        var jobs = alice.Jobs;
        var previous = await jobs.QueueAsync(SyncRequest(alias));
        await host.RunAsync(Guid.Parse(previous.Id));
        var good = Assert.Single(await agenda.ReadAsync(default));
        var continuation = "https://calendar.example.test/invalid-next-page";
        host.Provider.ReadFailure = fault switch
        {
            "throttle" => new AccountProviderException(AccountProviderFailure.Throttled),
            "offline" => new HttpRequestException("private-payload-value", null, HttpStatusCode.BadGateway),
            "unreadable" => new CalendarPayloadException("events", "$.value[*].start.dateTime"),
            _ => new CalendarPayloadException("calendars", "$.@odata.nextLink", continuation)
        };
        var log = new RecordingLogger();

        var failed = await jobs.QueueAsync(SyncRequest(alias));
        var error = Assert.IsAssignableFrom<JobFailureException>(
            await Record.ExceptionAsync(() => host.RunAsync(Guid.Parse(failed.Id), log)));
        Assert.Equal(expectedType, error.GetType());
        Assert.Equal(expectedCode, error.ErrorCode);
        Assert.DoesNotContain(log.Lines, line => line.Contains("private-payload-value", StringComparison.Ordinal));
        if (fault == "continuation")
        {
            Assert.Contains($"Rejected continuation: {continuation}", log.Lines);
        }
        var unchanged = Assert.Single(await agenda.ReadAsync(default));
        Assert.Equal(good.SyncedAt, unchanged.SyncedAt);
        Assert.Equal("Primary", Assert.Single(unchanged.Snapshot!.Calendars).Name);
    }

    [PostgresFact]
    public async Task SyncWithAnUnavailableProviderAsksToReconnectAndDropsTheCachedAgenda()
    {
        await using var host = await CalendarHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        var alias = await host.ConnectAsync(alice, "calendar");
        var agenda = alice.CalendarAgenda;
        var jobs = alice.Jobs;
        await host.RunAsync(Guid.Parse((await jobs.QueueAsync(SyncRequest(alias))).Id));
        Assert.NotNull(Assert.Single(await agenda.ReadAsync(default)).Snapshot);

        host.ProviderUnavailable = true;
        var failed = await jobs.QueueAsync(SyncRequest(alias));
        var error = Assert.IsType<JobReconnectException>(await Record.ExceptionAsync(() => host.RunAsync(Guid.Parse(failed.Id))));

        Assert.Equal("calendar_reconnect", error.ErrorCode);
        Assert.Null(Assert.Single(await agenda.ReadAsync(default)).Snapshot);
    }

    [PostgresTheory]
    [InlineData("transport")]
    [InlineData("unconfirmed")]
    [InlineData("rejected")]
    [InlineData("cancel")]
    [InlineData("expired")]
    public async Task CalendarApplyRequiresOneCurrentOwnedApprovalAndDoesNotRetryWrites(string stop)
    {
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
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => jobs.QueueAsync(confirm));
        await host.RunAsync(Guid.Parse(pending.Id));
        Assert.Empty(host.Provider.Writes);
        Assert.True(host.Provider.SawPreviewSource);
        var preview = Assert.IsType<WorkItemProgress>(await jobs.GetByIdAsync(pending.Id));
        Assert.Equal(host.Clock.GetUtcNow().AddMinutes(15), preview.CalendarPreviewExpires);
        Assert.Contains(preview.Summaries, step => step.Description == "2026-08-01 to 2026-08-15 UTC (end excluded).");
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => bob.Jobs.QueueAsync(confirm));
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => jobs.QueueAsync(confirm with { ConnectionAlias = source }));
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => jobs.QueueAsync(confirm with { Input = request }));

        if (stop != "expired")
        {
            var accounts = alice.AccountStore(host.Provider.Kind.Id);
            await accounts.BumpCacheGenerationAsync(source, default);
        }
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => jobs.QueueAsync(confirm));
        if (stop == "expired")
        {
            host.Clock.Advance(TimeSpan.FromMinutes(16));
        }

        var fresh = await jobs.QueueAsync(CalendarPreview());
        await host.RunAsync(Guid.Parse(fresh.Id));
        confirm = confirm with { PreviewJobId = Guid.Parse(fresh.Id) };
        var apply = await queue.EnqueueAsync(confirm, replaySafe: true, default);
        Assert.False(apply.ReplaySafe);
        Assert.Equal(dest, apply.ConnectionAlias);
        Assert.All(queue.ReadResult(apply)!.Summaries, step => Assert.Equal("Untouched", step.Value));
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => jobs.QueueAsync(confirm with { Id = "again" }));
        using var cancellation = new CancellationTokenSource();
        host.Provider.AfterWrite = async change =>
        {
            if (stop == "cancel")
            {
                Assert.True(await queue.CancelAsync(apply.Id, default));
                Assert.True(await host.System.GetRequiredService<IJobLeaseStore>().RenewAsync(await queue.GetAsync(apply.Id, default)
                    ?? throw new InvalidOperationException("The running job was not found."), default));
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
        if (stop == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.RunAsync(apply.Id, ct: cancellation.Token));
        }
        else
        {
            await host.RunAsync(apply.Id);
        }
        var finished = Assert.IsType<WorkItemProgress>(await jobs.GetByIdAsync(apply.Id.ToString()));
        Assert.Equal(stop == "cancel" ? WorkItemStatus.Cancelled : WorkItemStatus.Failed, finished.Status);
        var second = stop switch { "cancel" => "Untouched", "expired" or "rejected" => "Failed", _ => "Outcome unconfirmed" };
        Assert.Equal(new[] { "Applied", second, "Untouched" }, finished.Summaries.Select(step => step.Value));
        Assert.Equal(stop is "cancel" or "expired" ? ["first"] : new[] { "first", "second" }, host.Provider.Writes);
        if (stop == "rejected")
        {
            Assert.Equal("An event changed.", finished.Message);
        }
        Assert.Null(await queue.RetryAsync(apply.Id, default));
        Assert.Null(await host.System.GetRequiredService<IJobClaimStore>().ClaimAsync(default));

        await using var db = host.Factory.CreateDbContext();
        var saved = await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM calendar.change_plans""").SingleAsync();
        Assert.Equal(2, saved);
        var retention = Assert.Single(host.System.GetServices<IRetentionPolicy>());
        await retention.PruneAsync(host.Clock.GetUtcNow().AddMinutes(16), default);
        Assert.Equal(0, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM calendar.change_plans""").SingleAsync());

        TabWorkRequest CalendarPreview() => new(Guid.NewGuid().ToString("N"), "Calendar", "Preview", Kind: CalendarJobKinds.PreviewCalendarChanges,
            ConnectionAlias: dest) { Input = request };
    }

    [PostgresFact]
    public async Task ApplyRechecksProviderDataBeforeMakingAnyWrites()
    {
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
        var apply = await jobs.QueueAsync(new("apply", "Calendar", "Apply", Kind: CalendarJobKinds.ApplyCalendarChanges,
            PreviewJobId: Guid.Parse(preview.Id)));
        var applyId = Guid.Parse(apply.Id);
        Assert.Equal(Guid.Parse(preview.Id), (await jobs.GetByIdAsync(apply.Id))!.ConfirmedCalendarPreviewId);
        host.Provider.EventChanged = true;

        var stale = await Assert.ThrowsAsync<JobFailedException>(() => host.RunAsync(applyId));

        Assert.Equal("calendar_preview_stale", stale.ErrorCode);
        Assert.Empty(host.Provider.Writes);
    }

    [PostgresFact]
    public async Task UnreadableApplyPayloadDoesNotBreakTheOwnersJobList()
    {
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
        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
            $"""UPDATE jobs.jobs SET "Payload" = CAST({malformed} AS jsonb) WHERE "Id" = {apply.Id}"""));

        var listed = await jobs.GetAllAsync();
        Assert.Contains(listed, item => item.Id == preview.Id);
        var unreadable = Assert.Single(listed, item => item.Id == apply.Id.ToString());
        Assert.Null(unreadable.ConfirmedCalendarPreviewId);
        Assert.Contains("The saved job payload could not be read.", unreadable.Message);
    }

    private static TabWorkRequest SyncRequest(string alias) =>
        new(Guid.NewGuid().ToString("N"), "Calendar", "Refresh", Kind: CalendarJobs.Sync, ConnectionAlias: alias);

    private static IServiceProvider Services(ITayOsUser user) => ((IServiceScope)user).ServiceProvider;

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    private sealed class FakeCalendarProvider : IAccountProvider, IFeatureProvider<IAccountFeatureContext>, ICalendarReadFeature,
        ICalendarWriteFeature
    {
        public const string NoCalendar = "no-calendar-feature";
        public AccountProviderKind Kind { get; } = new("fake-calendar", "Synthetic calendar");
        public Exception? ReadFailure { get; set; }
        public Func<CalendarChange, Task>? AfterWrite { get; set; }
        public List<string> Writes { get; } = [];
        public bool SawPreviewSource { get; private set; }
        public bool EventChanged { get; set; }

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
            ReadFailure is { } error ? Task.FromException<ProviderCalendar[]>(error)
                : Task.FromResult<ProviderCalendar[]>([new("primary", "Primary", [])]);

        public Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, ICalendarWriteFeature? source, CancellationToken ct)
        {
            SawPreviewSource |= source is not null;
            return Task.FromResult(new CalendarChangeSet("Destination", "Source",
                [new("first", "Add", EventChanged ? "Changed" : "First", ""), new("second", "Add", "Second", ""), new("third", "Add", "Third", "")], []));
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

        /// <summary>Whether the account provider is unregistered, as when a provider is removed from configuration.</summary>
        internal bool ProviderUnavailable { get; set; }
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
            services.AddKeyedScoped<IAccountProvider>(Provider.Kind.Id, (_, _) => ProviderUnavailable ? null! : Provider);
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
                access: ConnectedAccountAccess.CalendarRead));
            return Assert.Single(await store.LoadAllAsync(default), a => a.DisplayName == account).ConnectionId;
        }

        internal async Task RunAsync(Guid expected, ILogger? log = null, CancellationToken ct = default)
        {
            var job = Assert.IsType<JobSnapshot>(await System.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
            Assert.Equal(expected, job.Id);
            var leases = System.GetRequiredService<IJobLeaseStore>();
            var entry = Assert.Single(Services.GetServices<JobRegistration>(), registration => registration.Kind == job.Kind);
            await using var user = await OpenAsync(job.OwnerId);
            try
            {
                var outcome = await entry.RunAsync(CalendarModuleTests.Services(user), job.Payload,
                    new WorkerJobContext(job, user, entry.Connection, leases, log), ct);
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
