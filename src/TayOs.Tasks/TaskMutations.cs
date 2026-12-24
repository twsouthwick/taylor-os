using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tasks;

internal sealed class TaskMutations(TaskStore store, ICurrentUser currentUser, IConnectedAccountRevisions revisions,
    IOwnerChangePublisher changes, ILogger<TaskMutations> logger) : ITaskMutations
{
    public Task<TaskMutationResult> CreateAsync(TaskSourceKey source, TaskListKey list, TaskDraft draft, CancellationToken ct)
    {
        ValidateDraft(draft, null);
        return WriteAsync(source, list, null, null, (write, _, token) => write.CreateAsync(list, draft, token), null, ct);
    }

    public Task<TaskMutationResult> EditAsync(TaskSourceKey source, TaskKey task, string version, TaskDraft updated, CancellationToken ct) =>
        WriteAsync(source, task.List, task, version, (write, current, token) => write.EditAsync(current!, updated, token),
            current => ValidateDraft(updated, current!.Fields.Due), ct);

    public Task<TaskMutationResult> SetCompletedAsync(TaskSourceKey source, TaskKey task, string version, bool completed,
        CancellationToken ct) =>
        WriteAsync(source, task.List, task, version, (write, current, token) => write.SetCompletedAsync(current!, completed, token), null, ct);

    private async Task<TaskMutationResult> WriteAsync(TaskSourceKey source, TaskListKey list, TaskKey? key, string? version,
        Func<IPreparedTaskWrite, TaskItem?, CancellationToken, Task<TaskWriteResult>> send, Action<TaskItem?>? validate,
        CancellationToken ct)
    {
        if (source.OwnerId != currentUser.User.Id || source.AccountAlias != list.AccountAlias)
            throw new UnauthorizedAccessException("The task must belong to the current owner and selected account.");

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

            if (key is not null)
            {
                var item = await db.Set<TaskItemRow>().SingleOrDefaultAsync(row => row.AccountAlias == list.AccountAlias &&
                    row.ListId == list.ListId && row.TaskId == key.TaskId, ct);
                if (item is null || item.Version != version)
                    return new TaskSnapshotChanged();
                current = item.ToItem();
            }
        }
        validate?.Invoke(current);

        if (await BindWriteAsync(source, ct) is not { } feature)
            return new TaskAccessLost(false);
        IPreparedTaskWrite prepared;
        try
        {
            // Token renewal can itself take the owner lock when saving a rotated token.
            prepared = await feature.PrepareAsync(ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            await RecordReconnectAsync(source, generation, ct);
            return new TaskAccessLost(true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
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

            // Commit the receipt before contacting the provider so a crash can't leave a write looking safe to repeat.
            row.Status = TaskSourceStatus.OutcomeUnconfirmed;
            row.Generation = attempt;
            await CommitAsync(db, ct);
        }
        changes.Publish(source.OwnerId, TaskChangeTopics.Sources(source.AccountAlias));

        TaskMutationResult result;
        await using (var db = await store.OpenAsync(CancellationToken.None, locked: true))
        {
            var row = await TaskStore.SourceAsync(db, source.AccountAlias, CancellationToken.None);
            if (row?.Generation != attempt)
                return new TaskSnapshotChanged();
            if (!TaskStore.CanWrite(await store.AccountAsync(db, source.AccountAlias, CancellationToken.None), source) ||
                await BindWriteAsync(source, CancellationToken.None) is null)
                result = new TaskAccessLost(false);
            else if (ct.IsCancellationRequested)
                result = new TaskWriteUnavailable();
            else
                result = await SendOnceAsync(prepared, current, list, key, send, ct);

            row.Status = result switch
            {
                TaskAccessLost { Reconnect: true } => TaskSourceStatus.Reconnect,
                TaskOutcomeUnconfirmed => TaskSourceStatus.OutcomeUnconfirmed,
                _ => TaskSourceStatus.Stale
            };
            row.Generation = Guid.NewGuid();
            try
            {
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
        return result;
    }

    private async Task<TaskMutationResult> SendOnceAsync(IPreparedTaskWrite prepared, TaskItem? current, TaskListKey list,
        TaskKey? key, Func<IPreparedTaskWrite, TaskItem?, CancellationToken, Task<TaskWriteResult>> send, CancellationToken ct)
    {
        try
        {
            return (await send(prepared, current, ct)) switch
            {
                TaskItem item when Matches(item) => item,
                TaskConflict conflict when Matches(conflict.Current) => conflict,
                TaskAccessLost access => access,
                _ => throw new InvalidOperationException("The provider returned an invalid Tasks write result.")
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning("Tasks write outcome could not be confirmed ({FailureType}).", ex.GetType().Name);
            return new TaskOutcomeUnconfirmed();
        }

        bool Matches(TaskItem item) => item.Key.List == list && !string.IsNullOrEmpty(item.Key.TaskId) &&
            (key is null || item.Key == key);
    }

    private async Task<ITaskWriteFeature?> BindWriteAsync(TaskSourceKey source, CancellationToken ct)
    {
        var (account, status) = await revisions.BindAsync(source.AccountAlias, source.Revision, ct);
        return status == AccountGrantBindingStatus.Bound && account?.Alias == source.AccountAlias &&
            account.Features.Get<ITaskReadFeature>() is not null ? account.Features.Get<ITaskWriteFeature>() : null;
    }

    private async Task RecordReconnectAsync(TaskSourceKey source, Guid generation, CancellationToken ct)
    {
        await using var db = await store.OpenAsync(ct, locked: true);
        var row = await TaskStore.SourceAsync(db, source.AccountAlias, ct);
        if (row?.Generation != generation || (await store.AccountAsync(db, source.AccountAlias, ct))?.Revision != source.Revision)
            return;
        row.Status = TaskSourceStatus.Reconnect;
        row.Generation = Guid.NewGuid();
        await CommitAsync(db, ct);
        changes.Publish(source.OwnerId, TaskChangeTopics.Sources(source.AccountAlias));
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
