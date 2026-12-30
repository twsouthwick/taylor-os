using Microsoft.Extensions.Logging;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tasks;

internal sealed class TaskMutations(ITayOsUser user, ITaskMutationStore store, IOwnerChangePublisher changes,
    ILogger<TaskMutations> logger) : ITaskMutations
{
    public Task<TaskMutationResult> CreateAsync(TaskSourceKey source, TaskListKey list, TaskDraft draft, CancellationToken ct) =>
        RunAsync(new(source, list, TaskWriteAction.Create, draft), null, ct);

    public Task<TaskMutationResult> EditAsync(TaskSourceKey source, TaskKey task, string version, TaskDraft updated, CancellationToken ct) =>
        RunAsync(new(source, task.List, TaskWriteAction.Edit, updated, task.TaskId, version), null, ct);

    public Task<TaskMutationResult> SetCompletedAsync(TaskSourceKey source, TaskKey task, string version, bool completed,
        CancellationToken ct) =>
        RunAsync(new(source, task.List, completed ? TaskWriteAction.Complete : TaskWriteAction.Reopen, null, task.TaskId, version), null, ct);

    internal async Task<TaskMutationResult> RunAsync(TaskWriteRequest request, TaskJobFence? fence, CancellationToken ct)
    {
        var (source, list, _, _, taskId, _) = request;
        TaskWritePolicy.Authorize(request, user.Id);
        var target = await store.ReadWriteTargetAsync(source, list, taskId, ct);
        if (TaskWritePolicy.Check(request, target) is { } stopped)
            return stopped;
        var current = target.Item;
        var generation = target.Source!.Generation;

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
            await MarkReconnectAsync(source, generation);
            return new TaskAccessLost(true);
        }
        catch (Exception ex) when (ex is not ProviderDisabledException &&
            (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            logger.LogWarning("Tasks write preparation failed ({FailureType}).", ex.GetType().Name);
            return new TaskWriteUnavailable();
        }

        // Save the checkpoint before contacting the provider so a crash can't leave a write looking safe to repeat.
        var attempt = Guid.NewGuid();
        switch (await store.CheckpointAsync(source, generation, attempt, fence, ct))
        {
            case TaskFenceResult.AccessLost:
                return new TaskAccessLost(false);
            case TaskFenceResult.SourceChanged:
                return new TaskSnapshotChanged();
            case TaskFenceResult.LeaseLost:
                throw new OperationCanceledException("The task change lost its job lease before the request was sent.", ct);
        }
        changes.Publish(source.OwnerId, TaskChangeTopics.Sources(source.AccountAlias));

        TaskMutationResult result;
        ProviderDisabledException? disabled = null;
        var receipt = Guid.NewGuid();
        await using (var hold = await store.HoldSendAsync(source, attempt, CancellationToken.None))
        {
            if (hold.Result == TaskFenceResult.SourceChanged)
                return new TaskSnapshotChanged();
            try
            {
                if (hold.Result == TaskFenceResult.AccessLost || await BindAsync(source, CancellationToken.None) is null)
                    result = new TaskAccessLost(false);
                else if (ct.IsCancellationRequested || fence is { } sendFence &&
                    !await hold.HoldsLeaseAsync(sendFence, CancellationToken.None))
                    result = new TaskWriteUnavailable();
                else
                    result = await SendOnceAsync(prepared, current, request, ct);
            }
            catch (ProviderDisabledException ex)
            {
                disabled = ex;
                result = new TaskWriteUnavailable();
            }

            var (status, confirmed) = TaskWritePolicy.Receipt(result, current);
            if (!await hold.SaveReceiptAsync(new(status, receipt, confirmed), CancellationToken.None))
                return new TaskOutcomeUnconfirmed();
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
        IReadOnlyList<TaskItem> items;
        try
        {
            items = await TaskRefresh.ReadItemsAsync(list, read, ct);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            await MarkReconnectAsync(source, receipt);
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
            if (await store.ReplaceListAsync(source, list, items, receipt, ct))
                changes.Publish(source.OwnerId, TaskChangeTopics.Sources(source.AccountAlias));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task MarkReconnectAsync(TaskSourceKey source, Guid? generation)
    {
        if (await store.MarkReconnectAsync(source, generation))
            changes.Publish(source.OwnerId, TaskChangeTopics.Sources(source.AccountAlias));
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
            return TaskWritePolicy.Accept(request, result);
        }
        catch (Exception ex) when (ex is not ProviderDisabledException)
        {
            logger.LogWarning("Tasks write outcome could not be confirmed ({FailureType}).", ex.GetType().Name);
            return new TaskOutcomeUnconfirmed();
        }
    }

    private async Task<(ITaskReadFeature Read, ITaskWriteFeature Write)?> BindAsync(TaskSourceKey source, CancellationToken ct)
    {
        var (account, status) = await user.BindAccountAsync(source.AccountAlias, source.Revision, ct);
        return status == AccountGrantBindingStatus.Bound && account?.Alias == source.AccountAlias &&
            account.Features.Get<ITaskReadFeature>() is { } read && account.Features.Get<ITaskWriteFeature>() is { } write
            ? (read, write) : null;
    }
}
