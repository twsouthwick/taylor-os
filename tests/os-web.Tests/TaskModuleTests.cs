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
    private const ConnectedAccountAccess Read = ConnectedAccountAccess.TasksRead;
    private const ConnectedAccountAccess Write = ConnectedAccountAccess.TasksWrite;
    private const string Primary = "Primary";
    private const string OtherList = "primary";
    private const string TaskId = "opaque-task";

    [PostgresFact]
    public async Task RefreshKeepsAccountAndListIdentitiesAndDoesNotPublishPartialOrObsoleteData()
    {
        await using var host = await TasksHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        await using var bob = await host.OpenAsync("bob");
        var personal = await host.ConnectAsync(alice, "Personal", Read);
        var work = await host.ConnectAsync(alice, "Work", Write);
        var other = await host.ConnectAsync(bob, "Other owner", Write);
        await host.ConnectAsync(alice, "Mail only", ConnectedAccountAccess.MailRead | ConnectedAccountAccess.CalendarRead);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RefreshAsync(bob, personal));

        await host.RefreshAsync(alice, personal);
        await host.RefreshAsync(alice, work);
        await host.RefreshAsync(bob, other);
        var first = await SourceAsync(alice, personal);
        Assert.False(first.HasWriteGrant);
        Assert.True((await SourceAsync(alice, work)).HasWriteGrant);
        Assert.Equal(2, (await alice.Tasks.Snapshots.ReadAsync(default)).Count);
        Assert.Equal(TaskId, Item(await SourceAsync(alice, work)).Key.TaskId);
        Assert.Equal("Other owner: Primary", Item(await SourceAsync(bob, other)).Fields.Title);
        Assert.Equal("Personal: Primary", Item(first).Fields.Title);
        Assert.Equal(TaskId, Item(first, OtherList).Key.TaskId);
        Assert.Equal("Personal: primary", Item(first, OtherList).Fields.Title);
        Assert.Equal(new DateOnly(2026, 8, 1), DueDate(Item(first), TimeZoneInfo.Utc));
        Assert.Equal(new DateOnly(2026, 8, 1), DueDate(Item(first, OtherList), TimeZoneInfo.Utc));

        host.Clock.Advance(TimeSpan.FromMinutes(1));
        host.Provider.AfterList = (_, list) => list == OtherList ? throw new HttpRequestException("private response") : Task.CompletedTask;
        var failure = await Assert.ThrowsAsync<JobFailedException>(() => host.RefreshAsync(alice, personal));
        Assert.Equal("tasks_unavailable", failure.ErrorCode);
        Assert.DoesNotContain("private response", failure.ToString());
        var stale = await SourceAsync(alice, personal);
        Assert.Equal(TaskSourceStatus.Stale, stale.Status);
        Assert.Equal(first.LastGoodAt, stale.LastGoodAt);
        Assert.Equal(first.Lists.SelectMany(list => list.Items), stale.Lists.SelectMany(list => list.Items));
        Assert.Equal(TaskSourceStatus.Fresh, (await SourceAsync(alice, work)).Status);

        using var refreshCancellation = new CancellationTokenSource();
        var refresh = await host.ClaimRefreshAsync(alice, personal);
        var leaseEnded = false;
        host.Provider.AfterList = async (_, _) =>
        {
            leaseEnded = await host.FinishAsync(refresh, WorkItemStatus.Cancelled);
            refreshCancellation.Cancel();
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        };
        await Assert.ThrowsAsync<JobReconnectException>(() => host.RunRefreshAsync(refresh, refreshCancellation.Token, finish: false));
        Assert.True(leaseEnded);
        var rejected = await SourceAsync(alice, personal);
        Assert.Equal(TaskSourceStatus.Reconnect, rejected.Status);
        Assert.Empty(rejected.Lists);

        host.Provider.AfterList = null;
        host.Provider.Unavailable = true;
        await using (var reopened = await host.OpenAsync("alice"))
        {
            var unbound = await SourceAsync(reopened, personal);
            Assert.Equal(TaskSourceStatus.Unavailable, unbound.Status);
            Assert.Empty(unbound.Lists);
        }
        host.Provider.Unavailable = false;

        host.Provider.AfterList = async (alias, list) =>
        {
            if (alias == work && list == OtherList)
                await host.ReconnectAsync(alice, work, "Work", Read);
        };
        await Assert.ThrowsAsync<JobFailedException>(() => host.RefreshAsync(alice, work));
        var reconnected = await SourceAsync(alice, work);
        Assert.Equal(TaskSourceStatus.NotRefreshed, reconnected.Status);
        Assert.False(reconnected.HasWriteGrant);
        Assert.Empty(reconnected.Lists);
        Assert.NotNull(await alice.AccountConnections().RemoveAsync(personal, default));
        Assert.Equal(work, Assert.Single(await alice.Tasks.Snapshots.ReadAsync(default)).Source.AccountAlias);
    }

    [PostgresFact]
    public async Task ScheduledRefreshReadsEveryTasksReadAccountAndSharesTheManualRefreshJob()
    {
        await using var host = await TasksHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        await using var bob = await host.OpenAsync("bob");
        var personal = await host.ConnectAsync(alice, "Personal", Read);
        var other = await host.ConnectAsync(bob, "Other owner", Read);
        await host.ConnectAsync(alice, "Mail only", ConnectedAccountAccess.MailRead | ConnectedAccountAccess.CalendarRead);
        var manual = await alice.Jobs.QueueAsync(
            new(Guid.NewGuid().ToString("N"), "Tasks", "Refresh", Kind: TaskJobKinds.Refresh, ConnectionAlias: personal));

        Assert.Equal(1, await host.EnqueueScheduledAsync());
        Assert.Equal(Guid.Parse(manual.Id), Assert.Single(await alice.JobQueue.ListAsync(default)).Id);
        var scheduled = Assert.Single(await bob.JobQueue.ListAsync(default));
        Assert.Equal((TaskJobKinds.Refresh, other), (scheduled.Kind, scheduled.ConnectionAlias));
        var writes = host.Provider.Writes.Count;

        await host.RunRefreshAsync(await host.ClaimAsync(manual));
        await host.RunRefreshAsync(await host.ClaimAsync(scheduled.Id));

        Assert.Equal(TaskSourceStatus.Fresh, (await SourceAsync(alice, personal)).Status);
        Assert.Equal("Other owner: Primary", Item(await SourceAsync(bob, other)).Fields.Title);
        Assert.Equal(writes, host.Provider.Writes.Count);
        Assert.Equal(0, await host.EnqueueScheduledAsync());
    }

    [PostgresFact]
    public async Task WritesFenceOwnerGrantListAndVersionAndNeverReplayAnUnconfirmedCreate()
    {
        await using var host = await TasksHost.CreateAsync(postgres);
        await using var alice = await host.OpenAsync("alice");
        await using var bob = await host.OpenAsync("bob");
        var personal = await host.ConnectAsync(alice, "Personal", Write);
        var work = await host.ConnectAsync(alice, "Work", Write);
        await host.RefreshAsync(alice, personal);
        await host.RefreshAsync(alice, work);
        var snapshot = await SourceAsync(alice, personal);
        var task = Item(snapshot);
        var draft = new TaskDraft("Synthetic edit", null, new TaskDue(new DateDue(new DateOnly(2026, 8, 2))));
        var edits = alice.Tasks.Mutations;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            bob.Tasks.Mutations.CreateAsync(snapshot.Source, task.Key.List, draft, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            edits.CreateAsync(snapshot.Source, new(work, task.Key.List.ListId), draft, default));
        Assert.True(await edits.EditAsync(snapshot.Source, new(new(personal, "missing list"), TaskId), task.Version, draft, default)
            is TaskSnapshotChanged);
        Assert.True(await edits.EditAsync(snapshot.Source, task.Key, "old-etag", draft, default) is TaskConflict);
        await Assert.ThrowsAsync<ArgumentException>(() => edits.CreateAsync(snapshot.Source, task.Key.List, draft with { Due = default(TaskDue) }, default));
        var timed = Item(snapshot, OtherList);
        await Assert.ThrowsAsync<ArgumentException>(() => edits.EditAsync(snapshot.Source, timed.Key, timed.Version,
            draft with { Due = new TaskDue(new TimedDue(DateTimeOffset.UnixEpoch)) }, default));
        Assert.Empty(host.Provider.Writes);

        var affected = alice.Changes.Watch(TaskChangeTopics.Sources(personal));
        var unaffected = alice.Changes.Watch(TaskChangeTopics.Sources(work));
        Assert.True(await edits.EditAsync(snapshot.Source, timed.Key, timed.Version, timed.Fields with { Notes = "Updated" }, default)
            is TaskItem);
        Assert.Equal(timed, Assert.Single(host.Provider.Writes));
        Assert.True(affected.HasChanged);
        Assert.False(unaffected.HasChanged);
        Assert.Equal(TaskSourceStatus.Fresh, (await SourceAsync(alice, personal)).Status);
        Assert.Equal(TaskSourceStatus.Fresh, (await SourceAsync(alice, work)).Status);

        await host.RefreshAsync(alice, personal);
        TaskSourceStatus? statusDuringCreate = null;
        host.Provider.AfterCreate = async () => statusDuringCreate = (await SourceAsync(alice, personal)).Status;
        host.Provider.WriteFailure = new HttpRequestException("private write failure");
        Assert.True(await edits.CreateAsync(snapshot.Source, task.Key.List, draft, default) is TaskOutcomeUnconfirmed);
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, statusDuringCreate);
        Assert.True(await edits.CreateAsync(snapshot.Source, task.Key.List, draft, default) is TaskSnapshotChanged);
        Assert.Equal(1, host.Provider.Creates);
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, (await SourceAsync(alice, personal)).Status);

        await host.RefreshAsync(alice, personal);
        using var writeCancellation = new CancellationTokenSource();
        host.Provider.AfterPrepare = () =>
        {
            writeCancellation.Cancel();
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        };
        var access = await edits.SetCompletedAsync(snapshot.Source, task.Key, task.Version, true, writeCancellation.Token);
        Assert.True(access is TaskAccessLost { Reconnect: true });
        var rejected = await SourceAsync(alice, personal);
        Assert.Equal(TaskSourceStatus.Reconnect, rejected.Status);
        Assert.Empty(rejected.Lists);

        await host.RefreshAsync(alice, personal);
        host.Provider.AfterPrepare = () => host.ReconnectAsync(alice, personal, "Personal", Read);
        Assert.True(await edits.SetCompletedAsync(snapshot.Source, task.Key, task.Version, true, default) is TaskAccessLost);
        Assert.Single(host.Provider.Writes);
        Assert.Empty((await SourceAsync(alice, personal)).Lists);
    }

    [PostgresFact]
    public async Task AnOverlappingRefreshWaitsForTheWriteEvenIfSavingItsReceiptFails()
    {
        await using var host = await TasksHost.CreateAsync(postgres);
        await using var owner = await host.OpenAsync("alice");
        var alias = await host.ConnectAsync(owner, "Personal", Write);
        await host.RefreshAsync(owner, alias);
        var snapshot = await SourceAsync(owner, alias);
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
        var write = owner.Tasks.Mutations
            .CreateAsync(snapshot.Source, Item(snapshot).Key.List, new("One write", null, null), default);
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
        Assert.True(await write is TaskOutcomeUnconfirmed);
        await read;
        Assert.True(locked);
        Assert.Equal(1, host.Provider.Creates);
        Assert.Equal(TaskSourceStatus.Fresh, (await SourceAsync(owner, alias)).Status);
    }

    [PostgresFact]
    public async Task QueuedChangesUseProtectedInputAndRereadOnlyTheirExactList()
    {
        await using var host = await TasksHost.CreateAsync(postgres);
        await using var owner = await host.OpenAsync("alice");
        await using var bob = await host.OpenAsync("bob");
        var alias = await host.ConnectAsync(owner, "Personal", Write);
        var otherAlias = await host.ConnectAsync(owner, "Work", Write);
        await host.RefreshAsync(owner, alias);
        await host.RefreshAsync(owner, otherAlias);
        var source = await SourceAsync(owner, alias);
        var list = Item(source, OtherList).Key.List;
        var draft = new TaskDraft("Sensitive test title", "Synthetic notes", new TaskDue(new DateDue(new(2026, 8, 2))));
        var request = new TaskWriteRequest(source.Source, list, TaskWriteAction.Create, draft);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.QueueWriteAsync(bob, request));
        var reads = new List<TaskListKey>();
        host.Provider.AfterList = (account, listId) =>
        {
            reads.Add(new(account, listId));
            return Task.CompletedTask;
        };

        var changed = owner.Changes.Watch(TaskChangeTopics.Sources(alias));
        var untouched = owner.Changes.Watch(TaskChangeTopics.Sources(otherAlias));
        var created = await host.QueueWriteAsync(owner, request);
        Assert.False(created.ReplaySafe);
        var job = await host.ClaimAsync(created);
        Assert.DoesNotContain(draft.Title, job.Payload);
        Assert.Equal("Task created.", (await host.RunWriteAsync(job)).Message);
        var items = (await SourceAsync(owner, alias)).Lists.Single(entry => entry.List.Key == list).Items;
        var item = Assert.Single(items, item => item.Fields.Title == draft.Title);
        Assert.Equal(draft, item.Fields);
        Assert.True(changed.HasChanged);
        Assert.False(untouched.HasChanged);
        Assert.Equal(Item(source), Item(await SourceAsync(owner, alias)));

        var edit = request with { Action = TaskWriteAction.Edit, TaskId = item.Key.TaskId, Version = item.Version,
            Draft = draft with { Notes = "Updated notes", Due = null } };
        await host.RunWriteAsync(await host.ClaimAsync(await host.QueueWriteAsync(owner, edit)));
        var stale = await host.ClaimAsync(await host.QueueWriteAsync(owner, edit));
        var conflict = await Assert.ThrowsAsync<JobFailedException>(() => host.RunWriteAsync(stale));
        Assert.Equal(TaskJobKinds.WriteConflict, conflict.ErrorCode);
        Assert.Single(host.Provider.Writes);

        item = await ReadCreatedAsync();
        Assert.Equal(edit.Draft, item.Fields);
        await CompleteAsync(TaskWriteAction.Complete, item);
        item = await ReadCreatedAsync();
        Assert.True(item.IsCompleted);
        await CompleteAsync(TaskWriteAction.Reopen, item);
        Assert.False((await ReadCreatedAsync()).IsCompleted);
        Assert.Equal([list, list, list, list], reads);

        async Task<TaskItem> ReadCreatedAsync() => Assert.Single((await SourceAsync(owner, alias)).Lists
            .Single(entry => entry.List.Key == list).Items, entry => entry.Key.TaskId == item.Key.TaskId);

        async Task CompleteAsync(TaskWriteAction action, TaskItem current) =>
            _ = await host.RunWriteAsync(await host.ClaimAsync(await host.QueueWriteAsync(owner,
                new(source.Source, list, action, TaskId: current.Key.TaskId, Version: current.Version))));
    }

    [PostgresFact]
    public async Task ProviderConflictRereadsTheCurrentVersionAndAmbiguousCreateIsNotReplayable()
    {
        await using var host = await TasksHost.CreateAsync(postgres);
        await using var owner = await host.OpenAsync("alice");
        var alias = await host.ConnectAsync(owner, "Personal", Write);
        await host.RefreshAsync(owner, alias);
        var source = await SourceAsync(owner, alias);
        var task = Item(source);
        host.Provider.ConflictWith = task with { Fields = task.Fields with { Notes = "Changed remotely" }, Version = "remote" };
        var edit = new TaskWriteRequest(source.Source, task.Key.List, TaskWriteAction.Edit,
            task.Fields with { Title = "Synthetic edit" }, task.Key.TaskId, task.Version);
        var stale = await host.ClaimAsync(await host.QueueWriteAsync(owner, edit));
        Assert.Equal(TaskJobKinds.WriteConflict, (await Assert.ThrowsAsync<JobFailedException>(() => host.RunWriteAsync(stale))).ErrorCode);
        var current = Item(await SourceAsync(owner, alias));
        Assert.Equal("remote", current.Version);
        Assert.Equal("Changed remotely", current.Fields.Notes);

        host.Provider.WriteFailure = new HttpRequestException("private write failure");
        var create = new TaskWriteRequest(source.Source, task.Key.List, TaskWriteAction.Create, new("One write", null, null));
        var queued = await host.QueueWriteAsync(owner, create);
        var job = await host.ClaimAsync(queued);
        var failure = await Assert.ThrowsAsync<JobFailedException>(() => host.RunWriteAsync(job));
        Assert.Equal(TaskJobKinds.WriteUnconfirmed, failure.ErrorCode);
        Assert.DoesNotContain("private write failure", failure.Message);
        Assert.Null(await owner.Jobs.RetryAsync(queued.Id));
        Assert.Equal(TaskSourceStatus.OutcomeUnconfirmed, (await SourceAsync(owner, alias)).Status);
        Assert.Equal(1, host.Provider.Creates);
    }

    private static async Task<TaskSourceSnapshot> SourceAsync(ITayOsUser owner, string alias) =>
        Assert.Single(await owner.Tasks.Snapshots.ReadAsync(default), source => source.Source.AccountAlias == alias);

    // Account connections and the orchestrator still read the user from its scope until they move onto the user.
    private static IServiceProvider Services(ITayOsUser user) => ((IServiceScope)user).ServiceProvider;

    private static TaskItem Item(TaskSourceSnapshot source, string listId = Primary) =>
        Assert.Single(Assert.Single(source.Lists, list => list.List.Key.ListId == listId).Items);

    private static DateOnly DueDate(TaskItem item, TimeZoneInfo zone) =>
        (item.Fields.Due ?? throw new InvalidOperationException("Expected a due date.")).InTimeZone(zone);

    private sealed class FakeProvider : IAccountProvider, IFeatureProvider<IAccountFeatureContext>
    {
        public AccountProviderKind Kind { get; } = new("fake-tasks", "Synthetic tasks");
        public bool Unavailable { get; set; }
        public Func<string, string, Task>? AfterList { get; set; }
        public Func<Task>? AfterPrepare { get; set; }
        public Func<Task>? AfterCreate { get; set; }
        public Exception? WriteFailure { get; set; }
        public TaskItem? ConflictWith { get; set; }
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

            public async Task<IPreparedTaskWrite> PrepareAsync(CancellationToken ct)
            {
                if (provider.AfterPrepare is { } after)
                    await after();
                return this;
            }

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
                if (provider.ConflictWith is { } remote)
                {
                    provider.ConflictWith = null;
                    provider._lists[remote.Key.List][remote.Key.TaskId] = remote;
                    return Task.FromResult<TaskWriteResult>(new TaskConflict(current));
                }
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

    private sealed class TasksHost(PostgresTestDatabase database) : IAsyncDisposable
    {
        internal FakeProvider Provider { get; } = new();
        internal FaultInterceptor Faults { get; } = new();
        internal FakeTimeProvider Clock { get; } = new(TimeProvider.System.GetUtcNow());
        private ServiceProvider _services = null!;
        private IDbContextFactory<TayOsDbContext> _factory = null!;
        private AsyncServiceScope _system;

        internal static async Task<TasksHost> CreateAsync(PostgresFixture postgres)
        {
            var host = new TasksHost(await postgres.CreateEmptyAsync());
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
            builder.TayOs.AddTasks().AddJobs().AddUserFeatures().AddSystemDbContextFactory().AddJobStateStore().AddConnectedAccountState();
            var services = builder.Services;
            SyntheticAccountModel.Register(builder.TayOs);
            builder.TayOs.AddAccountProvider<FakeProvider, SyntheticAccountRow>(Provider.Kind,
                    _ => AccountProviderConfiguration.NotConfigured(Provider.Kind))
                .AddAccountScopes(Provider.Kind.Id, Read, ["synthetic.read"], typeof(ITaskReadFeature))
                .AddAccountScopes(Provider.Kind.Id, Write, ["synthetic.write"], typeof(ITaskWriteFeature));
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
            services.AddKeyedScoped<IAccountProvider>(Provider.Kind.Id, (_, _) => Provider.Unavailable ? null! : Provider);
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

        internal async Task ReconnectAsync(ITayOsUser owner, string alias, string account, ConnectedAccountAccess access)
        {
            var target = await owner.AccountConnections().GetReconnectTargetAsync(Provider.Kind.Id, alias, default);
            Assert.NotNull(target);
            await SaveGrantAsync(owner, account, access, target);
        }

        private async Task SaveGrantAsync(ITayOsUser owner, string account, ConnectedAccountAccess access, ReconnectTarget? target)
        {
            var store = owner.AccountConnections();
            Assert.Equal(target is null ? "connected" : "reconnected", await store.SaveAsync(Provider.Kind.Id, target, new(account, account),
                new("synthetic-access", "synthetic-refresh", Clock.GetUtcNow().AddHours(1), "synthetic-client"), default, access: access));
        }

        internal async Task RefreshAsync(ITayOsUser owner, string alias) =>
            await RunRefreshAsync(await ClaimRefreshAsync(owner, alias));

        internal Task<int> EnqueueScheduledAsync()
        {
            var schedule = Assert.Single(_services.GetServices<AccountSyncSchedule>());
            return new AccountSyncScheduler(_services.GetRequiredService<IOwnerScopeFactory>(), [schedule], Clock,
                    _services.GetRequiredService<ITransientFailureDetector>(), NullLogger<AccountSyncScheduler>.Instance)
                .EnqueueDueAsync(schedule, default);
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
                var outcome = await registration.RunAsync(Services(user), job.Payload,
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
                var outcome = await registration.RunAsync(Services(user), job.Payload,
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
