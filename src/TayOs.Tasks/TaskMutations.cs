using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tasks;

internal sealed class TaskMutations(TaskStore store, IConnectedAccountRevisions revisions,
    IJobStateStore jobs, IOwnerChangePublisher changes, ILogger<TaskMutations> logger) : ITaskMutations
{
    public Task<TaskMutationResult> CreateAsync(TaskSourceKey source, TaskListKey list, TaskDraft draft, CancellationToken ct) =>
        RunAsync(new(source, list, TaskWriteAction.Create, draft), null, ct);

    public Task<TaskMutationResult> EditAsync(TaskSourceKey source, TaskKey task, string version, TaskDraft updated, CancellationToken ct) =>
        RunAsync(new(source, task.List, TaskWriteAction.Edit, updated, task.TaskId, version), null, ct);

    public Task<TaskMutationResult> SetCompletedAsync(TaskSourceKey source, TaskKey task, string version, bool completed,
        CancellationToken ct) =>
        RunAsync(new(source, task.List, completed ? TaskWriteAction.Complete : TaskWriteAction.Reopen, null, task.TaskId, version), null, ct);

    internal async Task<TaskMutationResult> RunAsync(TaskWriteRequest request, JobLease? lease, CancellationToken ct)
    {
        var (source, list, action, draft, taskId, version) = request;
        if (source.OwnerId != store.User.Id || source.AccountAlias != list.AccountAlias)
            throw new UnauthorizedAccessException("The task must belong to the current owner and selected account.");
        if (action == TaskWriteAction.Create)
            ValidateDraft(draft!, null);

        TaskItem? current = null;
        Guid generation;
        await using (var db = await store.OpenAsync(ct))
        {
            if (!TaskStore.CanWrite(await store.AccountAsync(db, source.AccountAlias, ct), source))
                return new TaskAccessLost(false);
            var snapshot = await TaskStore.SourceAsync(db, source.AccountAlias, ct);
            if (snapshot is not { Status: TaskSourceStatus.Fresh } || snapshot.Revision != source.Revision ||
                !await db.Set<TaskListRow>().AnyAsync(row => row.AccountAlias == list.AccountAlias && row.ListId == list.ListId, ct))
                return new TaskSnapshotChanged();
            generation = snapshot.Generation;

            if (taskId is not null)
            {
                var item = await db.Set<TaskItemRow>().SingleOrDefaultAsync(row => row.AccountAlias == list.AccountAlias &&
                    row.ListId == list.ListId && row.TaskId == taskId, ct);
                if (item is null)
                    return new TaskSnapshotChanged();
                current = item.ToItem();
                if (current.Version != version)
                    return new TaskConflict(current);
                if (action == TaskWriteAction.Edit)
                    ValidateDraft(draft!, current.Fields.Due);
                if (action == (current.IsCompleted ? TaskWriteAction.Complete : TaskWriteAction.Reopen))
                    return current;
            }
        }

        if (await BindAsync(source, ct) is not { } features)
            return new TaskAccessLost(false);
        IPreparedTaskWrite prepared;
        try
        {
            // Token renewal can itself take the owner lock when saving a rotated token.
            prepared = await features.Write.PrepareAsync(ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            await store.MarkReconnectAsync(source, generation);
            return new TaskAccessLost(true);
        }
        catch (Exception ex) when (ex is not ProviderDisabledException &&
            (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            logger.LogWarning("Tasks write preparation failed ({FailureType}).", ex.GetType().Name);
            return new TaskWriteUnavailable();
        }

        var attempt = Guid.NewGuid();
        await using (var db = await store.OpenAsync(ct, locked: true))
        {
            if (!TaskStore.CanWrite(await store.AccountAsync(db, source.AccountAlias, ct), source))
                return new TaskAccessLost(false);
            var row = await TaskStore.SourceAsync(db, source.AccountAlias, ct);
            if (row?.Generation != generation || row.Revision != source.Revision)
                return new TaskSnapshotChanged();
            if (lease is { } attemptLease && !await jobs.HoldsLeaseAsync(db, attemptLease, lockForCommit: true, ct))
                throw new OperationCanceledException("The task change lost its job lease before the request was sent.", ct);

            // Commit the receipt before contacting the provider so a crash can't leave a write looking safe to repeat.
            row.Status = TaskSourceStatus.OutcomeUnconfirmed;
            row.Generation = attempt;
            await CommitAsync(db, ct);
        }
        changes.Publish(source.OwnerId, TaskChangeTopics.Sources(source.AccountAlias));

        TaskMutationResult result;
        ProviderDisabledException? disabled = null;
        var receipt = Guid.NewGuid();
        await using (var db = await store.OpenAsync(CancellationToken.None, locked: true))
        {
            var row = await TaskStore.SourceAsync(db, source.AccountAlias, CancellationToken.None);
            if (row?.Generation != attempt)
                return new TaskSnapshotChanged();
            try
            {
                if (!TaskStore.CanWrite(await store.AccountAsync(db, source.AccountAlias, CancellationToken.None), source) ||
                    await BindAsync(source, CancellationToken.None) is null)
                    result = new TaskAccessLost(false);
                else if (ct.IsCancellationRequested || lease is { } sendLease &&
                    !await jobs.HoldsLeaseAsync(db, sendLease, lockForCommit: false, CancellationToken.None))
                    result = new TaskWriteUnavailable();
                else
                    result = await SendOnceAsync(prepared, current, request, ct);
            }
            catch (ProviderDisabledException ex)
            {
                disabled = ex;
                result = new TaskWriteUnavailable();
            }

            row.Status = result switch
            {
                TaskAccessLost { Reconnect: true } => TaskSourceStatus.Reconnect,
                TaskOutcomeUnconfirmed => TaskSourceStatus.OutcomeUnconfirmed,
                TaskWriteUnavailable => TaskSourceStatus.Fresh,
                _ => TaskSourceStatus.Stale
            };
            row.Generation = receipt;
            try
            {
                var confirmed = result switch
                {
                    TaskItem saved => saved,
                    TaskConflict conflict when conflict.Current.Version != current?.Version => conflict.Current,
                    _ => null
                };
                if (confirmed is not null)
                {
                    await TaskStore.Items(db, list).Where(item => item.TaskId == confirmed.Key.TaskId)
                        .ExecuteDeleteAsync(CancellationToken.None);
                    db.Set<TaskItemRow>().Add(TaskItemRow.FromItem(source.OwnerId, confirmed));
                }
                await CommitAsync(db, CancellationToken.None);
            }
            catch (Exception ex) when (ex is DbException or DbUpdateException)
            {
                // The durable marker still prevents a retry if recording the provider's reply failed.
                logger.LogWarning("Tasks write receipt could not be saved ({FailureType}).", ex.GetType().Name);
                return new TaskOutcomeUnconfirmed();
            }
        }
        changes.Publish(source.OwnerId, TaskChangeTopics.Sources(source.AccountAlias));
        if (disabled is not null)
            throw disabled;
        if (result is TaskItem or TaskConflict && !ct.IsCancellationRequested)
            await RefreshListAsync(source, list, features.Read, receipt, ct);
        return result;
    }

    private async Task RefreshListAsync(TaskSourceKey source, TaskListKey list, ITaskReadFeature read, Guid receipt, CancellationToken ct)
    {
        TaskItemRow[] items;
        try
        {
            items = await TaskRefresh.ReadItemsAsync(source.OwnerId, list, read, ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            await store.MarkReconnectAsync(source, receipt);
            return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            logger.LogWarning("Cannot reread the affected task list ({FailureType}).", ex.GetType().Name);
            return;
        }

        try
        {
            await using var db = await store.OpenAsync(ct, locked: true);
            var row = await TaskStore.SourceAsync(db, source.AccountAlias, ct);
            if (row?.Generation != receipt || (await store.AccountAsync(db, source.AccountAlias, ct))?.Revision != source.Revision)
                return;
            await TaskStore.Items(db, list).ExecuteDeleteAsync(ct);
            db.Set<TaskItemRow>().AddRange(items);
            row.Status = TaskSourceStatus.Fresh;
            row.Generation = Guid.NewGuid();
            await CommitAsync(db, ct);
            changes.Publish(source.OwnerId, TaskChangeTopics.Sources(source.AccountAlias));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogWarning("Cannot save the affected task list ({FailureType}).", ex.GetType().Name);
        }
    }

    private async Task<TaskMutationResult> SendOnceAsync(IPreparedTaskWrite prepared, TaskItem? current, TaskWriteRequest request,
        CancellationToken ct)
    {
        try
        {
            var result = request.Action switch
            {
                TaskWriteAction.Create => await prepared.CreateAsync(request.List, request.Draft!, ct),
                TaskWriteAction.Edit => await prepared.EditAsync(current!, request.Draft!, ct),
                TaskWriteAction.Complete or TaskWriteAction.Reopen => await prepared.SetCompletedAsync(current!,
                    request.Action == TaskWriteAction.Complete, ct),
                _ => throw new InvalidOperationException("Invalid task action.")
            };
            return result switch
            {
                TaskItem item when Matches(item) => item,
                TaskConflict conflict when Matches(conflict.Current) => conflict,
                TaskAccessLost access => access,
                _ => throw new InvalidOperationException("The provider returned an invalid Tasks write result.")
            };
        }
        catch (Exception ex) when (ex is not ProviderDisabledException)
        {
            logger.LogWarning("Tasks write outcome could not be confirmed ({FailureType}).", ex.GetType().Name);
            return new TaskOutcomeUnconfirmed();
        }

        bool Matches(TaskItem item) => item.Key.List == request.List && !string.IsNullOrEmpty(item.Key.TaskId) &&
            (request.TaskId is null || item.Key.TaskId == request.TaskId);
    }

    private async Task<(ITaskReadFeature Read, ITaskWriteFeature Write)?> BindAsync(TaskSourceKey source, CancellationToken ct)
    {
        var (account, status) = await revisions.BindAsync(store.User, source.AccountAlias, source.Revision, ct);
        return status == AccountGrantBindingStatus.Bound && account?.Alias == source.AccountAlias &&
            account.Features.Get<ITaskReadFeature>() is { } read && account.Features.Get<ITaskWriteFeature>() is { } write
            ? (read, write) : null;
    }

    private static async Task CommitAsync(TayOsDbContextBase db, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
    }

    private static void ValidateDraft(TaskDraft draft, TaskDue? previous)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.Title);
        if (draft.Due is { } due && due is not DateDue &&
            !(due is TimedDue timed && previous is { } existing && existing is TimedDue old && timed.At == old.At))
            throw new ArgumentException("Only a date-only due date or an unchanged timed due date can be saved.", nameof(draft));
    }
}
