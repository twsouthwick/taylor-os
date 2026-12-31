using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Jobs;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class TaskModuleTests(PostgresFixture postgres)
{
    private static readonly ConnectedAccountAccess Read = TasksAccountAccess.Read;
    private static readonly ConnectedAccountAccess Write = TasksAccountAccess.Write;
    private const string Primary = "Primary";
    private const string OtherList = "primary";
    private const string TaskId = "opaque-task";

    [PostgresFact]
    public async Task ScheduledRefreshReadsEveryTasksReadAccountAndSharesTheManualRefreshJob()
    {
        // Arrange
        await using var host = await TasksHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        await using var bob = await host.OpenAsync("bob");
        var personal = await host.ConnectAsync(alice, "Personal", Read);
        var other = await host.ConnectAsync(bob, "Other owner", Read);
        await host.ConnectAsync(alice, "Mail only", MailAccountAccess.Read | CalendarAccountAccess.Read);
        var manual = await alice.Jobs.QueueAsync(
            new(Guid.NewGuid().ToString("N"), "Tasks", "Refresh", Kind: TaskJobKinds.Refresh, ConnectionAlias: personal));
        var writes = host.Provider.Writes.Count;

        // Act
        await host.EnqueueScheduledAsync();
        var aliceJobs = await alice.JobQueue.ListAsync(default);
        var bobJobs = await bob.JobQueue.ListAsync(default);
        await host.RunRefreshAsync(await host.ClaimAsync(manual));
        await host.RunRefreshAsync(await host.ClaimAsync(bobJobs.First().Id));
        var aliceSources = await alice.Tasks.Snapshots.ReadAsync(default);
        var bobSources = await bob.Tasks.Snapshots.ReadAsync(default);
        var writesAfterRefresh = host.Provider.Writes.Count;
        await host.EnqueueScheduledAsync();
        var aliceJobsAfterRefresh = await alice.JobQueue.ListAsync(default);
        var bobJobsAfterRefresh = await bob.JobQueue.ListAsync(default);

        // Assert
        Assert.Equal(Guid.Parse(manual.Id), Assert.Single(aliceJobs).Id);
        var scheduled = Assert.Single(bobJobs);
        Assert.Equal((TaskJobKinds.Refresh, other), (scheduled.Kind, scheduled.ConnectionAlias));
        Assert.Equal(TaskSourceStatus.Fresh, Source(aliceSources, personal).Status);
        Assert.Equal("Other owner: Primary", Item(Source(bobSources, other)).Fields.Title);
        Assert.Equal(writes, writesAfterRefresh);
        Assert.Single(aliceJobsAfterRefresh);
        Assert.Single(bobJobsAfterRefresh);
    }

    [PostgresFact]
    public async Task AnOverlappingRefreshWaitsForTheWriteEvenIfSavingItsReceiptFails()
    {
        // Arrange
        await using var host = await TasksHost.CreateAsync(postgres);
        await using var owner = await host.OpenAsync("alice");
        var alias = await host.ConnectAsync(owner, "Personal", Write);
        await host.RefreshAsync(owner, alias);
        var initialSources = await owner.Tasks.Snapshots.ReadAsync(default);
        var snapshot = initialSources.First(source => source.Source.AccountAlias == alias);
        var list = snapshot.Lists.First(entry => entry.List.Key.ListId == Primary).Items.First().Key.List;
        var refresh = await host.ClaimRefreshAsync(owner, alias);
        var enteredSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshReachedLock = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(15);
        host.Provider.AfterCreate = async () =>
        {
            enteredSend.SetResult();
            await releaseSend.Task.WaitAsync(timeout);
            host.Faults.Arm(sql => sql.Contains("UPDATE tasks.sources", StringComparison.Ordinal));
        };

        // Act
        var write = owner.Tasks.Mutations
            .CreateAsync(snapshot.Source, list, new("One write", null, null), default);
        await enteredSend.Task.WaitAsync(timeout);
        host.Provider.AfterList = (_, _) =>
        {
            refreshReachedLock.TrySetResult(false);
            return Task.CompletedTask;
        };
        host.Faults.ArmBefore(sql => sql.Contains("FROM owners", StringComparison.Ordinal) &&
            sql.Contains("FOR UPDATE", StringComparison.Ordinal), () =>
        {
            refreshReachedLock.TrySetResult(true);
            return Task.CompletedTask;
        });
        var read = host.RunRefreshAsync(refresh);
        bool locked;
        try
        {
            locked = await refreshReachedLock.Task.WaitAsync(timeout);
        }
        finally
        {
            releaseSend.TrySetResult();
        }
        var writeOutcome = await write;
        await read;
        var sources = await owner.Tasks.Snapshots.ReadAsync(default);

        // Assert
        _ = Item(Source(initialSources, alias));
        Assert.True(writeOutcome is TaskOutcomeUnconfirmed);
        Assert.True(locked);
        Assert.Equal(1, host.Provider.Creates);
        Assert.Equal(TaskSourceStatus.Fresh, Source(sources, alias).Status);
    }

    [PostgresFact]
    public async Task AQueuedChangeIsAdmittedOnlyForItsOwnerKeepsItsInputProtectedAndIsNeverRetriedWhenUnconfirmed()
    {
        // Arrange
        await using var host = await TasksHost.CreateAsync(postgres);
        await using var owner = await host.OpenAsync("alice");
        await using var bob = await host.OpenAsync("bob");
        var alias = await host.ConnectAsync(owner, "Personal", Write);
        await host.RefreshAsync(owner, alias);
        var initialSources = await owner.Tasks.Snapshots.ReadAsync(default);
        var source = initialSources.First(source => source.Source.AccountAlias == alias);
        var list = source.Lists.First(entry => entry.List.Key.ListId == Primary).Items.First().Key.List;
        var create = new TaskWriteRequest(source.Source, list, TaskWriteAction.Create,
            new("Sensitive test title", "Synthetic notes", null));
        host.Provider.WriteFailure = new HttpRequestException("private write failure");

        // Act
        var otherOwner = await Record.ExceptionAsync(() => host.QueueWriteAsync(bob, create));
        var queued = await host.QueueWriteAsync(owner, create);
        var job = await host.ClaimAsync(queued);
        var failure = await Record.ExceptionAsync(() => host.RunWriteAsync(job));
        var retry = await owner.Jobs.RetryAsync(queued.Id);
        var sources = await owner.Tasks.Snapshots.ReadAsync(default);

        // Assert
        _ = Item(Source(initialSources, alias));
        Assert.IsType<InvalidOperationException>(otherOwner);
        Assert.False(queued.ReplaySafe);
        Assert.DoesNotContain(create.Draft!.Title, job.Payload);
        Assert.Equal(TaskJobKinds.WriteUnconfirmed, Assert.IsType<JobFailedException>(failure).ErrorCode);
        Assert.Null(retry);
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, Source(sources, alias).Status);
        Assert.Equal(1, host.Provider.Creates);
    }

    [PostgresFact]
    public async Task TheRetentionSweepRemovesListsReadBeforeTheAccountsMaximumCacheAge()
    {
        // Arrange
        await using var host = await TasksHost.CreateAsync(postgres, tayOs =>
            tayOs.AddAccountDataUse(FakeProvider.KindId, new(ModelUse.Allowed, TimeSpan.FromHours(2))));
        await using var owner = await host.OpenAsync("alice");
        var old = await host.ConnectAsync(owner, "Old", Read);
        var recent = await host.ConnectAsync(owner, "Recent", Read);
        await host.RefreshAsync(owner, old);
        host.Clock.Advance(TimeSpan.FromMinutes(90));
        await host.RefreshAsync(owner, recent);
        host.Clock.Advance(TimeSpan.FromMinutes(40));
        var generation = await host.ReadGenerationAsync(owner, old);

        // Act
        await host.RunRetentionSweepAsync();
        var sources = await owner.Tasks.Snapshots.ReadAsync(default);
        var currentGeneration = await host.ReadGenerationAsync(owner, old);

        // Assert
        var purged = Source(sources, old);
        Assert.Equal((TaskSourceStatus.NotRefreshed, null), (purged.Status, purged.LastGoodAt));
        Assert.Empty(purged.Lists);
        Assert.NotEqual(generation, currentGeneration);
        var retained = Source(sources, recent);
        Assert.Equal(TaskSourceStatus.Fresh, retained.Status);
        Assert.Equal("Recent: Primary", Item(retained).Fields.Title);
    }

    [PostgresFact]
    public async Task ADisconnectSucceedsWhenItsPurgeFailsAfterTheCommitAndTheSweepStillRemovesTheData()
    {
        // Arrange
        var held = new HeldAccountData();
        await using var host = await TasksHost.CreateAsync(postgres, tayOs =>
        {
            tayOs.Builder.Services.AddSingleton(held);
            tayOs.AddAccountDataRetention<FlakyRetention>();
        });
        await using var owner = await host.OpenAsync("alice");
        var gone = await host.ConnectAsync(owner, "Gone", Read);
        var kept = await host.ConnectAsync(owner, "Kept", Read);
        held.Removed = gone;
        held.Aliases.AddRange([gone, kept]);

        // Act
        var removed = await owner.AccountConnections().RemoveAsync(gone, default);
        await host.RunRetentionSweepAsync();
        var remaining = await owner.AccountConnections().LoadAllAsync(default);

        // Assert
        Assert.Equal(host.Provider.Kind.Id, removed);
        Assert.Equal(kept, Assert.Single(remaining).ConnectionId);
        Assert.Equal([false], held.ConnectionSeenByImmediatePurge);
        Assert.Equal([kept], held.Aliases);
    }

    private static TaskSourceSnapshot Source(IEnumerable<TaskSourceSnapshot> sources, string alias) =>
        Assert.Single(sources, source => source.Source.AccountAlias == alias);

    // Account connections and the orchestrator still read the user from its scope until they move onto the user.
    private static IServiceProvider Services(ITayOsUser user) => ((IServiceScope)user).ServiceProvider;

    private static TaskItem Item(TaskSourceSnapshot source, string listId = Primary) =>
        Assert.Single(Assert.Single(source.Lists, list => list.List.Key.ListId == listId).Items);

    private sealed class FakeProvider : IAccountProvider, IFeatureProvider<IAccountFeatureContext>
    {
        public const string KindId = "fake-tasks";
        public AccountProviderKind Kind { get; } = new(KindId, "Synthetic tasks");
        public Func<string, string, Task>? AfterList { get; set; }
        public Func<Task>? AfterCreate { get; set; }
        public Exception? WriteFailure { get; set; }
        public List<TaskItem> Writes { get; } = [];
        public int Creates { get; private set; }
        private readonly Dictionary<TaskListKey, Dictionary<string, TaskItem>> _lists = [];

        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.ProviderRow<SyntheticAccountRow>() is not null)
            {
                var feature = new Features(this, context.Host.Alias, context.Host.DisplayName);
                context.Bind<ITaskReadFeature>(() => feature);
                context.Bind<ITaskWriteFeature>(() => feature);
            }
            return next();
        }

        private sealed class Features(FakeProvider provider, string alias, string name) : ITaskReadFeature, ITaskWriteFeature, IPreparedTaskWrite
        {
            public Task<IReadOnlyList<TaskListInfo>> ListListsAsync(CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<TaskListInfo>>([new(new(alias, Primary), "Same name"), new(new(alias, OtherList), "Same name")]);

            public async Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskListKey list, CancellationToken ct)
            {
                if (provider.AfterList is { } after)
                    await after(alias, list.ListId);
                TaskDue due = list.ListId == Primary ? new DateDue(new(2026, 8, 1)) :
                    new TimedDue(new(2026, 8, 1, 2, 0, 0, TimeSpan.FromHours(1)));
                if (!provider._lists.TryGetValue(list, out var items))
                {
                    items = new(StringComparer.Ordinal) { [TaskId] = new(new(list, TaskId), new($"{name}: {list.ListId}", null, due), false, "version") };
                    provider._lists.Add(list, items);
                }
                return items.Values.ToArray();
            }

            public Task<IPreparedTaskWrite> PrepareAsync(CancellationToken ct) => Task.FromResult<IPreparedTaskWrite>(this);

            public async Task<TaskWriteResult> CreateAsync(TaskListKey list, TaskDraft draft, CancellationToken ct)
            {
                provider.Creates++;
                if (provider.AfterCreate is { } after)
                    await after();
                if (provider.WriteFailure is { } failure)
                    throw failure;
                var item = new TaskItem(new(list, $"new-{provider.Creates}"), draft, false, "new-version");
                provider._lists[list][item.Key.TaskId] = item;
                return item;
            }

            public Task<TaskWriteResult> EditAsync(TaskItem current, TaskDraft updated, CancellationToken ct)
            {
                provider.Writes.Add(current);
                return SaveAsync(current with { Fields = updated });
            }

            public Task<TaskWriteResult> SetCompletedAsync(TaskItem current, bool completed, CancellationToken ct)
            {
                provider.Writes.Add(current);
                return SaveAsync(current with { IsCompleted = completed });
            }

            private Task<TaskWriteResult> SaveAsync(TaskItem item)
            {
                var saved = item with { Version = $"version-{provider.Writes.Count}" };
                provider._lists[item.Key.List][item.Key.TaskId] = saved;
                return Task.FromResult<TaskWriteResult>(saved);
            }
        }
    }

    private sealed class HeldAccountData
    {
        public string? Removed { get; set; }
        public List<string> Aliases { get; } = [];
        public List<bool> ConnectionSeenByImmediatePurge { get; } = [];
    }

    /// <summary>A module's account data kept in memory. Its first purge records whether the removal committed, then fails.</summary>
    private sealed class FlakyRetention(HeldAccountData held) : IAccountDataRetention
    {
        public IQueryable<Guid> Owners(TayOsDbContextBase db) =>
            db.Set<AccountConnection>().IgnoreQueryFilters().Select(connection => connection.OwnerId);

        public async Task PurgeAsync(ITayOsUser user, DateTimeOffset now, CancellationToken ct)
        {
            if (held.ConnectionSeenByImmediatePurge.Count == 0)
            {
                await using var db = await user.Data.CreateDbContextAsync(ct);
                held.ConnectionSeenByImmediatePurge.Add(
                    await db.Set<AccountConnection>().AnyAsync(connection => connection.Alias == held.Removed, ct));
                throw new InvalidOperationException("Synthetic purge failure.");
            }
            foreach (var alias in held.Aliases.ToArray())
            {
                if (await user.ReadCacheCutoffAsync(alias, now, ct) is not null)
                    held.Aliases.Remove(alias);
            }
        }
    }

    private sealed class TasksHost(PostgresTestDatabase database) : IAsyncDisposable
    {
        internal FakeProvider Provider { get; } = new();
        internal FaultInterceptor Faults { get; } = new();
        internal FakeTimeProvider Clock { get; } = new(TimeProvider.System.GetUtcNow());
        private ServiceProvider _services = null!;
        private IDbContextFactory<TayOsDbContext> _factory = null!;
        private AsyncServiceScope _system;

        internal static async Task<TasksHost> CreateAsync(PostgresFixture postgres, Action<ITayOsBuilder>? configure = null)
        {
            var host = new TasksHost(await postgres.CreateEmptyAsync());
            try
            {
                await host.InitializeAsync(configure);
                return host;
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        private async Task InitializeAsync(Action<ITayOsBuilder>? configure)
        {
            var builder = Host.CreateApplicationBuilder();
            builder.TayOs.AddTasks().AddJobs().AddUserFeatures().AddSystemDbContextFactory().AddJobStateStore().AddConnectedAccountState();
            configure?.Invoke(builder.TayOs);
            var services = builder.Services;
            SyntheticAccountModel.Register(builder.TayOs);
            builder.TayOs.AddAccountProvider<FakeProvider, SyntheticAccountRow>(Provider.Kind,
                    _ => AccountProviderConfiguration.NotConfigured(Provider.Kind))
                .AddAccountScopes(Provider.Kind.Id, TasksAccountAccess.ReadId, ["synthetic.read"], typeof(ITaskReadFeature))
                .AddAccountScopes(Provider.Kind.Id, TasksAccountAccess.WriteId, ["synthetic.write"], typeof(ITaskWriteFeature));
            await using (var model = services.BuildServiceProvider())
            {
                _factory = database.CreateContextFactory(model.GetServices<IDbModelBuilderPlugin>(), Faults);
            }
            await PostgresTestDatabase.ApplyMigrationsAsync(_factory, services);

            services.AddOwnerChanges();
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddTaylorOsExecutionScopes();
            services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
            services.AddJobSystemStore();
            builder.TayOs.AddAccountFeatures().AddAccountBindingClients().UseFakeAccountLinks(optIn: false);
            services.AddSingleton<ConnectedAccountScopes>();
            services.AddSingleton(new ConnectedAccountSettings(builder.TayOs.AccountProviders, _ => null));
            services.AddKeyedScoped<IAccountProvider>(Provider.Kind.Id, (_, _) => Provider);
            services.AddHttpClient();
            _services = services.BuildServiceProvider(validateScopes: true);
            _system = await _services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        }

        internal async Task<IOpenTayOsUser> OpenAsync(string subject) =>
            await OpenAsync(await new AppUserStore(_factory, Clock).ResolveAsync("https://sign-in.example.test", subject, null, default));

        private ValueTask<IOpenTayOsUser> OpenAsync(Guid owner) =>
            _services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(owner));

        internal async Task<string> ConnectAsync(ITayOsUser owner, string account, ConnectedAccountAccess access)
        {
            await owner.Providers.SetEnabledAsync(Provider.Kind.Id, true, default);
            await SaveGrantAsync(owner, account, access, null);
            return Assert.Single(await owner.AccountConnections().LoadAllAsync(default),
                grant => grant.DisplayName == account).ConnectionId;
        }

        private async Task SaveGrantAsync(ITayOsUser owner, string account, ConnectedAccountAccess access, ReconnectTarget? target)
        {
            var store = owner.AccountConnections();
            Assert.Equal(target is null ? "connected" : "reconnected", await store.SaveAsync(Provider.Kind.Id, target, new(account, account),
                new("synthetic-access", "synthetic-refresh", Clock.GetUtcNow().AddHours(1), "synthetic-client"), default, access: access));
        }

        /// <summary>The fence pending mutations and list-refresh receipts carry, which Tasks keeps internal.</summary>
        internal async Task<Guid> ReadGenerationAsync(ITayOsUser owner, string alias)
        {
            await using var db = await _factory.CreateDbContextAsync();
            return await db.Database.SqlQuery<Guid>(
                $"""SELECT "Generation" AS "Value" FROM tasks.sources WHERE "OwnerId" = {owner.Id} AND "AccountAlias" = {alias}""")
                .SingleAsync();
        }

        /// <summary>Runs the hourly retention sweep once, as the platform does in a system scope.</summary>
        internal async Task RunRetentionSweepAsync()
        {
            await using var scope = await _services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
            foreach (var policy in scope.ServiceProvider.GetServices<IRetentionPolicy>())
                await policy.PruneAsync(Clock.GetUtcNow(), default);
        }

        internal async Task RefreshAsync(ITayOsUser owner, string alias) =>
            await RunRefreshAsync(await ClaimRefreshAsync(owner, alias));

        internal Task EnqueueScheduledAsync()
        {
            var schedule = Assert.Single(_services.GetServices<AccountSyncSchedule>());
            return new AccountSyncScheduler(_services.GetRequiredService<IOwnerScopeFactory>(),
                    _services.GetRequiredService<IAccountSyncDueConnections>(), [schedule], Clock,
                    _services.GetRequiredService<ITransientFailureDetector>(), NullLogger<AccountSyncScheduler>.Instance)
                .RunOnceAsync(default);
        }

        internal async Task<JobSnapshot> ClaimRefreshAsync(ITayOsUser owner, string alias) =>
            await ClaimAsync(await owner.Jobs.QueueAsync(
                new(Guid.NewGuid().ToString("N"), "Tasks", "Refresh", Kind: TaskJobKinds.Refresh, ConnectionAlias: alias)));

        internal Task<WorkItemProgress> QueueWriteAsync(ITayOsUser owner, TaskWriteRequest request) =>
            owner.Jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), "Tasks",
                "Change", Kind: TaskJobKinds.Write, ConnectionAlias: request.Source.AccountAlias) { Input = request });

        internal Task<JobSnapshot> ClaimAsync(WorkItemProgress work) => ClaimAsync(Guid.Parse(work.Id));

        internal async Task<JobSnapshot> ClaimAsync(Guid id)
        {
            var system = _system.ServiceProvider;
            var job = Assert.IsType<JobSnapshot>(await system.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
            Assert.Equal(id, job.Id);
            return job;
        }

        internal async Task<JobOutcome> RunWriteAsync(JobSnapshot job)
        {
            var leases = _system.ServiceProvider.GetRequiredService<IJobLeaseStore>();
            var registration = Assert.Single(_services.GetServices<JobRegistration>(), entry => entry.Kind == TaskJobKinds.Write);
            await using var user = await OpenAsync(job.OwnerId);
            try
            {
                var outcome = await registration.RunAsync(Services(user).GetRequiredService<IJobHandlerResolver>(), job.Payload,
                    new WorkerJobContext(job, user, registration.Connection, leases), default);
                Assert.True(await FinishAsync(job, WorkItemStatus.Completed, outcome));
                return outcome;
            }
            catch (JobFailureException)
            {
                Assert.True(await FinishAsync(job, WorkItemStatus.Failed));
                throw;
            }
        }

        internal Task<bool> FinishAsync(JobSnapshot job, WorkItemStatus status, JobOutcome? outcome = null) =>
            _system.ServiceProvider.GetRequiredService<IJobLeaseStore>().FinishAsync(job, status,
                outcome?.Message ?? "Synthetic refresh did not complete.", null, outcome?.Result, TimeSpan.Zero, default);

        internal async Task RunRefreshAsync(JobSnapshot job, CancellationToken ct = default, bool finish = true)
        {
            var leases = _system.ServiceProvider.GetRequiredService<IJobLeaseStore>();
            var registration = Assert.Single(_services.GetServices<JobRegistration>(), entry => entry.Kind == TaskJobKinds.Refresh);
            await using var user = await OpenAsync(job.OwnerId);
            try
            {
                var outcome = await registration.RunAsync(Services(user).GetRequiredService<IJobHandlerResolver>(), job.Payload,
                    new WorkerJobContext(job, user, registration.Connection, leases), ct);
                if (finish)
                    Assert.True(await FinishAsync(job, WorkItemStatus.Completed, outcome));
            }
            catch (JobFailureException)
            {
                if (finish)
                    Assert.True(await FinishAsync(job, WorkItemStatus.Failed));
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _system.DisposeAsync();
            if (_services is not null)
                await _services.DisposeAsync();
            await database.DisposeAsync();
        }
    }
}
