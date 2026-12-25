using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tasks;

internal sealed class TaskRefresh(IConnectedAccountRevisions revisions,
    IJobStateStore jobs, TimeProvider clock, IOwnerChangePublisher changes) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken ct)
    {
        var store = UserTasks.Of(context.User).Store;
        var connection = context.Connection ?? throw ConnectionChanged();
        var alias = connection.Alias;
        var (source, generation) = await BeginReadAsync(store, context, alias, ct);
        var (account, binding) = await revisions.BindAsync(context.User, alias, source.Revision, ct);
        if (binding == AccountGrantBindingStatus.GrantMissing)
            throw Unavailable();
        if (binding == AccountGrantBindingStatus.RevisionChanged)
            throw ConnectionChanged();
        if (binding == AccountGrantBindingStatus.ProviderUnavailable)
        {
            await RecordAsync(TaskSourceStatus.Unavailable, null);
            throw new JobFailedException("tasks_unavailable", "The Tasks provider is unavailable.");
        }
        if (account?.Alias != alias || account.Features.Get<ITaskReadFeature>() is not { } feature)
            throw ConnectionChanged();

        List<TaskListRow> lists;
        try
        {
            lists = await ReadAllAsync(source, feature, ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            await store.MarkReconnectAsync(source, generation);
            throw new JobReconnectException("Reconnect this account before refreshing Tasks.", "tasks_reconnect");
        }
        catch (Exception ex) when (ex is not ProviderDisabledException &&
            (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            // Provider exceptions can contain private response data. Do not attach them to job failures.
            context.Log.LogWarning("Tasks refresh failed ({FailureType}).", ex.GetType().Name);
            await RecordAsync(TaskSourceStatus.Unavailable, null);
            throw new JobFailedException("tasks_unavailable", "Tasks could not be refreshed. The last good snapshot was kept.");
        }

        await RecordAsync(TaskSourceStatus.Fresh, lists);
        return new(new([], [], 1, 0), "Tasks refreshed.");

        async Task RecordAsync(TaskSourceStatus status, List<TaskListRow>? replacement)
        {
            await using var db = await store.OpenAsync(ct, locked: true);
            if (!await jobs.HoldsLeaseAsync(db, context.Job.Lease, lockForCommit: true, ct))
                throw new OperationCanceledException("The Tasks refresh lost its job lease.", ct);
            var row = await TaskStore.SourceAsync(db, alias, ct);
            var current = await store.AccountAsync(db, alias, ct) ?? throw Unavailable();
            if (current.Revision != source.Revision || row?.Generation != generation)
                throw ConnectionChanged();
            row = await TaskStore.ResetGrantAsync(db, row, source, ct);
            if (replacement is not null)
            {
                await TaskStore.DeleteListsAsync(db, alias, ct);
                db.Set<TaskListRow>().AddRange(replacement);
                row.LastGoodAt = clock.GetUtcNow();
            }
            // Only a complete read can restore visibility after a rejected grant or clear an unconfirmed write.
            row.Status = status == TaskSourceStatus.Unavailable ? row.Status switch
            {
                TaskSourceStatus.Reconnect or TaskSourceStatus.OutcomeUnconfirmed => row.Status,
                _ when row.LastGoodAt is not null => TaskSourceStatus.Stale,
                _ => status
            } : status;
            row.Generation = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            await db.Database.CommitTransactionAsync(ct);
            changes.Publish(source.OwnerId, TaskChangeTopics.Sources(alias));
        }
    }

    private async Task<(TaskSourceKey Source, Guid? Generation)> BeginReadAsync(TaskStore store, JobContext context, string alias,
        CancellationToken ct)
    {
        await using var db = await store.OpenAsync(ct, locked: true);
        if (db.CurrentOwnerId != context.User.Id)
            throw ConnectionChanged();
        var state = await store.AccountAsync(db, alias, ct) ?? throw Unavailable();
        var row = await TaskStore.SourceAsync(db, alias, ct);
        if (row is { Status: TaskSourceStatus.OutcomeUnconfirmed } && row.Revision == state.Revision)
        {
            if (!await jobs.HoldsLeaseAsync(db, context.Job.Lease, lockForCommit: true, ct))
                throw new OperationCanceledException("The Tasks refresh lost its job lease.", ct);
            // The owner lock waits out any write already sending. Advance its marker so a write
            // that hasn't started sending can't run behind this read if its receipt later fails.
            row.Generation = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
        }
        await db.Database.CommitTransactionAsync(ct);
        return (new(context.User.Id, alias, state.Revision), row?.Generation);
    }

    private static async Task<List<TaskListRow>> ReadAllAsync(TaskSourceKey source, ITaskReadFeature feature, CancellationToken ct)
    {
        var lists = new List<TaskListRow>();
        var keys = new HashSet<TaskListKey>();
        foreach (var list in await feature.ListListsAsync(ct))
        {
            if (list.Key.AccountAlias != source.AccountAlias || string.IsNullOrEmpty(list.Key.ListId) || !keys.Add(list.Key))
                throw new InvalidOperationException("The provider returned an invalid Tasks list identity.");
            var row = new TaskListRow
            {
                OwnerId = source.OwnerId, AccountAlias = source.AccountAlias, ListId = list.Key.ListId, Name = list.Name
            };
            row.Items.AddRange(await ReadItemsAsync(source.OwnerId, list.Key, feature, ct));
            lists.Add(row);
        }
        return lists;
    }

    internal static async Task<TaskItemRow[]> ReadItemsAsync(Guid ownerId, TaskListKey list, ITaskReadFeature feature, CancellationToken ct)
    {
        var keys = new HashSet<TaskKey>();
        return (await feature.ListTasksAsync(list, ct)).Select(item =>
        {
            if (item.Key.List != list || string.IsNullOrEmpty(item.Key.TaskId) || !keys.Add(item.Key))
                throw new InvalidOperationException("The provider returned an invalid task identity.");
            return TaskItemRow.FromItem(ownerId, item);
        }).ToArray();
    }

    private static JobFailedException ConnectionChanged() =>
        new("tasks_source_changed", "The Tasks source changed. Queue a new refresh.");

    private static JobFailedException Unavailable() =>
        new("tasks_unavailable", "The Tasks source is unavailable.");
}

internal sealed class TaskRefreshAdmission(IConnectedAccountState accounts, IConnectedAccountRevisions revisions, IJobStateStore jobs)
    : IJobAdmissionPolicy, IJobRetryPolicy
{
    public JobKind Kind => TaskJobKinds.Refresh;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        if (request.ConnectionAlias is not { } alias || await TaskStore.AccountAsync(accounts, db, alias, ct) is not { } state ||
            (await revisions.BindAsync(user, alias, state.Revision, ct)).Account?.Features.Get<ITaskReadFeature>() is null)
            throw new InvalidOperationException("Select an owned account with Tasks read access.");
        return new(alias);
    }

    public Task<bool> CanRetryAsync(Guid originalJobId, TayOsDbContextBase db, CancellationToken ct)
    {
        var readable = TaskStore.ReadableAccounts(accounts, db);
        return jobs.Query(db).AnyAsync(job => job.Id == originalJobId &&
            readable.Any(account => account.Alias == job.ConnectionAlias), ct);
    }
}
