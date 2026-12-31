using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tasks.Tests;

/// <summary>Composes <c>AddTasks()</c> for one opened owner, with an in-memory task store and a scripted provider.</summary>
internal sealed class TasksTestHost : IAsyncDisposable
{
    public const string Primary = "Primary";
    public const string OtherList = "primary";
    public const string TaskId = "opaque-task";
    public static readonly DateTimeOffset Now = new(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly TayOsTestHost _host = new();
    private readonly InMemoryAccountGrants _grants = new();
    private readonly AccountProviderKind _kind = new("fake-tasks", "Synthetic tasks");
    private TayOsTestHost.OpenedUser _user = null!;

    private TasksTestHost(Guid owner)
    {
        Owner = owner;
        Store = new(owner);
    }

    public Guid Owner { get; }
    public FakeTimeProvider Clock { get; } = new(Now);
    public InMemoryTaskMutationStore Store { get; }
    public FakeTasks Provider { get; } = new();
    public InMemoryOwnerChanges Changes => _host.Changes;
    public ITayOsUser User => _user;
    public ITaskMutations Mutations => _user.Tasks.Mutations;

    public static async Task<TasksTestHost> CreateAsync(bool supportsWrites = true, bool credential = false)
    {
        var test = new TasksTestHost(Guid.NewGuid());
        try
        {
            test._host.With<ITaskMutationStore>(test.Store)
                .With<TimeProvider>(test.Clock)
                .With<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
                .With<IJobStateStore>(Substitute.For<IJobStateStore>())
                .Configure(builder =>
                {
                    builder.AddTasks();
                    if (credential)
                    {
                        builder.AddCredentialAccountAccess(test._kind.Id, TasksAccountAccess.ReadId, typeof(ITaskReadFeature));
                        if (supportsWrites)
                            builder.AddCredentialAccountAccess(test._kind.Id, TasksAccountAccess.WriteId, typeof(ITaskWriteFeature));
                    }
                    else
                    {
                        builder.AddAccountScopes(test._kind.Id, TasksAccountAccess.ReadId, ["tasks.read"], typeof(ITaskReadFeature));
                        if (supportsWrites)
                            builder.AddAccountScopes(test._kind.Id, TasksAccountAccess.WriteId, ["tasks.write"], typeof(ITaskWriteFeature));
                    }
                });
            test._user = await test._host.OpenUserAsync(test.Owner,
                features => features.Set<IUserAccountGrants>(test._grants));
            return test;
        }
        catch
        {
            await test.DisposeAsync();
            throw;
        }
    }

    /// <summary>Connects an account with Tasks read access, and write access when <paramref name="write"/> is set.</summary>
    public string Connect(string alias, bool write = true)
    {
        Bind(alias, Store.Connect(alias, alias, write).Revision, write);
        return alias;
    }

    /// <summary>Replaces the account's grant with a new revision, as reconnecting it in Accounts does.</summary>
    public void Reconnect(string alias, bool write) => Bind(alias, Store.Reconnect(alias, write).Revision, write);

    /// <summary>Keeps the grant but unregisters its provider, as removing it from configuration does.</summary>
    public async Task RemoveProviderAsync(string alias) =>
        _grants.Set(alias, (await SourceAsync(alias)).Source.Revision, null);

    private void Bind(string alias, Guid revision, bool write)
    {
        var account = Substitute.For<IConnectedAccount>();
        var features = new FeatureCollection();
        var feature = Provider.For(alias);
        features.Set<ITaskReadFeature>(feature);
        if (write)
            features.Set<ITaskWriteFeature>(feature);
        account.Alias.Returns(alias);
        account.Provider.Returns(_kind);
        account.DisplayName.Returns(alias);
        account.Features.Returns(features);
        _grants.Set(alias, revision, account);
        _user.Features.SetKeyed<IConnectedAccount>(alias, account);
    }

    /// <summary>Opens another owner on the same host, sharing the first owner's registered store.</summary>
    public Task<TayOsTestHost.OpenedUser> OpenOtherOwnerAsync() =>
        _host.OpenUserAsync(Guid.NewGuid(), features => features.Set<IUserAccountGrants>(_grants));

    public async Task<TaskSourceSnapshot> SourceAsync(string alias) =>
        Assert.Single(await _user.Tasks.Snapshots.ReadAsync(default), source => source.Source.AccountAlias == alias);

    public static TaskItem Item(TaskSourceSnapshot source, string listId = Primary) =>
        Assert.Single(Assert.Single(source.Lists, list => list.List.Key.ListId == listId).Items);

    /// <summary>Runs a Tasks refresh as the owner's job on <paramref name="alias"/>.</summary>
    public Task<JobOutcome> RefreshAsync(string alias, Guid? jobId = null, CancellationToken ct = default) =>
        RunAsync(TaskJobKinds.Refresh, alias, jobId ?? Guid.NewGuid(), ct);

    /// <summary>Saves the change as a queued write job's input, then runs that job on the change's account.</summary>
    public Task<JobOutcome> RunWriteAsync(TaskWriteRequest request, string? alias = null, Guid? jobId = null)
    {
        var id = jobId ?? Guid.NewGuid();
        Store.Queue(id, request);
        return RunAsync(TaskJobKinds.Write, alias ?? request.List.AccountAlias, id, default);
    }

    private async Task<JobOutcome> RunAsync(JobKind kind, string alias, Guid id, CancellationToken ct)
    {
        var registration = _user.Services.GetServices<JobRegistration>().Single(job => job.Kind == kind);
        var payload = JsonSerializer.Serialize(new DashboardJobPayload("Tasks", "Tasks", null));
        var attempt = new Attempt(new(id, Guid.NewGuid(), kind, 1, alias, new(_user.Id, id, Guid.NewGuid())), _user,
            registration.Connection);
        return await registration.RunAsync(_user.Services.GetRequiredService<IJobHandlerResolver>(), payload, attempt, ct);
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private sealed class Attempt(JobInfo job, ITayOsUser user, JobConnection connection)
        : JobContext(job, user, connection, 0, 0, null)
    {
        public override JobResult? PartialResult => null;

        protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken) => Task.FromResult(true);

        protected override Task<bool> SaveWriteReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken) => Task.FromResult(true);
    }
}

/// <summary>
/// A provider with two lists per account whose IDs differ only by case. Each list starts with one task; writes are recorded.
/// </summary>
internal sealed class FakeTasks
{
    private readonly Dictionary<TaskListKey, Dictionary<string, TaskItem>> _lists = [];

    public Func<string, string, Task>? AfterList { get; set; }
    public string ListName { get; set; } = "Same name";
    public Func<Task>? AfterPrepare { get; set; }
    public Func<Task>? AfterCreate { get; set; }
    public Exception? WriteFailure { get; set; }
    public TaskItem? ConflictWith { get; set; }
    public TaskItem? AnswerWith { get; set; }
    public List<TaskItem> Writes { get; } = [];
    public List<TaskListKey> Reads { get; } = [];
    public int Creates { get; private set; }

    public Features For(string alias) => new(this, alias);

    /// <summary>Changes a task at the provider, as an edit from another app does.</summary>
    public void Set(TaskItem item) => _lists[item.Key.List][item.Key.TaskId] = item;

    internal sealed class Features(FakeTasks provider, string alias) : ITaskReadFeature, ITaskWriteFeature, IPreparedTaskWrite
    {
        public Task<IReadOnlyList<TaskListInfo>> ListListsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TaskListInfo>>([new(new(alias, TasksTestHost.Primary), provider.ListName),
                new(new(alias, TasksTestHost.OtherList), provider.ListName)]);

        public async Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskListKey list, CancellationToken ct)
        {
            provider.Reads.Add(list);
            if (provider.AfterList is { } after)
                await after(alias, list.ListId);
            TaskDue due = list.ListId == TasksTestHost.Primary ? new DateDue(new(2026, 8, 1)) :
                new TimedDue(new(2026, 8, 1, 2, 0, 0, TimeSpan.FromHours(1)));
            if (!provider._lists.TryGetValue(list, out var items))
            {
                items = new(StringComparer.Ordinal)
                {
                    [TasksTestHost.TaskId] = new(new(list, TasksTestHost.TaskId), new($"{alias}: {list.ListId}", null, due), false, "version")
                };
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
            if (provider.AnswerWith is { } answer)
                return Task.FromResult<TaskWriteResult>(answer);
            var saved = item with { Version = $"version-{provider.Writes.Count}" };
            provider._lists[item.Key.List][item.Key.TaskId] = saved;
            return Task.FromResult<TaskWriteResult>(saved);
        }
    }
}
