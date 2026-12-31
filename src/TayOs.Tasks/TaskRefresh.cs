using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tasks;

internal sealed class TaskRefresh(TimeProvider clock, IOwnerChangePublisher changes) : IJobHandler<DashboardJobPayload>
{
    public async Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext context, CancellationToken ct)
    {
        var store = UserTasks.Of(context.User).Store;
        var connection = context.Connection ?? throw ConnectionChanged();
        var alias = connection.Alias;
        var lease = context.Job.Lease;
        var fence = new TaskJobFence(lease.OwnerId, lease.JobId, lease.Token);
        var start = await store.BeginRefreshAsync(alias, fence, ct);
        if (start.Result == TaskFenceResult.AccessLost)
            throw Unavailable();
        if (start.Result == TaskFenceResult.LeaseLost)
            throw new OperationCanceledException("The Tasks refresh lost its job lease.", ct);
        var source = new TaskSourceKey(context.User.Id, alias, start.Revision);
        var generation = start.Source?.Generation;
        var (account, binding) = await context.User.BindAccountAsync(alias, source.Revision, ct);
        if (binding == AccountGrantBindingStatus.GrantMissing)
            throw Unavailable();
        if (binding == AccountGrantBindingStatus.RevisionChanged)
            throw ConnectionChanged();
        if (binding == AccountGrantBindingStatus.ProviderUnavailable)
        {
            await RecordAsync(null);
            throw new JobFailedException("tasks_unavailable", "The Tasks provider is unavailable.");
        }
        if (account?.Alias != alias || account.Features.Get<ITaskReadFeature>() is not { } feature)
            throw ConnectionChanged();

        List<TaskListSnapshot> lists;
        try
        {
            lists = await ReadAllAsync(alias, feature, ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            if (await store.MarkReconnectAsync(source, generation))
                changes.Publish(source.OwnerId, TaskChangeTopics.Sources(alias));
            throw new JobReconnectException("Reconnect this account before refreshing Tasks.", "tasks_reconnect");
        }
        catch (Exception ex) when (ex is not ProviderDisabledException &&
            (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            // Provider exceptions can contain private response data. Do not attach them to job failures.
            context.Log.LogWarning("Tasks refresh failed ({FailureType}).", ex.GetType().Name);
            var message = "Tasks could not be refreshed. The last good snapshot was kept.";
            if (ex is AccountProviderException { Detail: { } detail } &&
                (await store.ReadSourceAsync(alias, source.Revision, ct))?.Lists
                    .FirstOrDefault(list => list.List.Key.ListId == detail.SourceId) is { } stored)
                message += " " + detail.Describe(stored.List.Name);
            await RecordAsync(null);
            throw new JobFailedException("tasks_unavailable", message);
        }

        await RecordAsync(lists);
        return new(new([], [], 1, 0), "Tasks refreshed.");

        async Task RecordAsync(List<TaskListSnapshot>? replacement)
        {
            var record = new TaskRefreshRecord(TaskWritePolicy.RefreshStatus(start.Source, source.Revision, replacement is not null),
                replacement, replacement is null ? null : clock.GetUtcNow());
            switch (await store.RecordRefreshAsync(source, generation, record, fence, ct))
            {
                case TaskFenceResult.LeaseLost:
                    throw new OperationCanceledException("The Tasks refresh lost its job lease.", ct);
                case TaskFenceResult.AccessLost:
                    throw Unavailable();
                case TaskFenceResult.SourceChanged:
                    throw ConnectionChanged();
            }
            changes.Publish(source.OwnerId, TaskChangeTopics.Sources(alias));
        }
    }

    private static async Task<List<TaskListSnapshot>> ReadAllAsync(string alias, ITaskReadFeature feature, CancellationToken ct)
    {
        var lists = new List<TaskListSnapshot>();
        var keys = new HashSet<TaskListKey>();
        foreach (var list in await feature.ListListsAsync(ct))
        {
            if (list.Key.AccountAlias != alias || string.IsNullOrEmpty(list.Key.ListId) || !keys.Add(list.Key))
                throw new InvalidOperationException("The provider returned an invalid Tasks list identity.");
            lists.Add(new(list, await ReadItemsAsync(list.Key, feature, ct)));
        }
        return lists;
    }

    internal static async Task<IReadOnlyList<TaskItem>> ReadItemsAsync(TaskListKey list, ITaskReadFeature feature, CancellationToken ct)
    {
        var keys = new HashSet<TaskKey>();
        return (await feature.ListTasksAsync(list, ct)).Select(item =>
        {
            if (item.Key.List != list || string.IsNullOrEmpty(item.Key.TaskId) || !keys.Add(item.Key))
                throw new InvalidOperationException("The provider returned an invalid task identity.");
            return item;
        }).ToArray();
    }

    private static JobFailedException ConnectionChanged() =>
        new("tasks_source_changed", "The Tasks source changed. Queue a new refresh.");

    private static JobFailedException Unavailable() =>
        new("tasks_unavailable", "The Tasks source is unavailable.");
}

internal sealed class TaskRefreshAdmission(IConnectedAccountState accounts, IJobStateStore jobs)
    : IJobAdmissionPolicy, IJobRetryPolicy
{
    public JobKind Kind => TaskJobKinds.Refresh;

    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct)
    {
        if (request.ConnectionAlias is not { } alias || await TaskStore.AccountAsync(accounts, db, alias, ct) is not { } state ||
            (await user.BindAccountAsync(alias, state.Revision, ct)).Account?.Features.Get<ITaskReadFeature>() is null)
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
