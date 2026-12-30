namespace TayOs.Tasks;

/// <summary>The rules a task change and a refresh follow. It reads no state.</summary>
internal static class TaskWritePolicy
{
    /// <summary>Rejects a change made for another owner or for a list on another account than its source.</summary>
    internal static void Authorize(TaskWriteRequest request, Guid ownerId)
    {
        if (request.Source.OwnerId != ownerId || request.Source.AccountAlias != request.List.AccountAlias)
            throw new UnauthorizedAccessException("The task must belong to the current owner and selected account.");
    }

    /// <summary>
    /// Checks a change against what's saved before anything is sent. Returns the change's outcome when it must stop, or null
    /// when it may be sent for <paramref name="target"/>'s source marker and task.
    /// </summary>
    internal static TaskMutationResult? Check(TaskWriteRequest request, TaskWriteTarget target)
    {
        if (request.Action == TaskWriteAction.Create)
            ValidateDraft(request.Draft!, null);
        if (!target.CanWrite)
            return new TaskAccessLost(false);
        if (target.Source is not { Status: TaskSourceStatus.Fresh } source || source.Revision != request.Source.Revision ||
            !target.ListExists)
            return new TaskSnapshotChanged();
        if (request.TaskId is null)
            return null;
        if (target.Item is not { } current)
            return new TaskSnapshotChanged();
        if (current.Version != request.Version)
            return new TaskConflict(current);
        if (request.Action == TaskWriteAction.Edit)
            ValidateDraft(request.Draft!, current.Fields.Due);
        if (request.Action == (current.IsCompleted ? TaskWriteAction.Complete : TaskWriteAction.Reopen))
            return current;
        return null;
    }

    /// <summary>Accepts a provider's answer only for the requested list and task.</summary>
    internal static TaskMutationResult Accept(TaskWriteRequest request, TaskWriteResult result)
    {
        return result switch
        {
            TaskItem item when Matches(item) => item,
            TaskConflict conflict when Matches(conflict.Current) => conflict,
            TaskAccessLost access => access,
            _ => throw new InvalidOperationException("The provider returned an invalid Tasks write result.")
        };

        bool Matches(TaskItem item) => item.Key.List == request.List && !string.IsNullOrEmpty(item.Key.TaskId) &&
            (request.TaskId is null || item.Key.TaskId == request.TaskId);
    }

    /// <summary>The source's status and the task to save after the provider answered.</summary>
    internal static (TaskSourceStatus Status, TaskItem? Confirmed) Receipt(TaskMutationResult result, TaskItem? current) => (
        result switch
        {
            TaskAccessLost { Reconnect: true } => TaskSourceStatus.Reconnect,
            TaskOutcomeUnconfirmed => TaskSourceStatus.OutcomeUnconfirmed,
            TaskWriteUnavailable => TaskSourceStatus.Fresh,
            _ => TaskSourceStatus.Stale
        },
        result switch
        {
            TaskItem saved => saved,
            TaskConflict conflict when conflict.Current.Version != current?.Version => conflict.Current,
            _ => null
        });

    /// <summary>
    /// The status a refresh saves. Only a complete read can restore visibility after a rejected grant or clear an
    /// unconfirmed write; a failed read keeps the last good lists as stale.
    /// </summary>
    internal static TaskSourceStatus RefreshStatus(TaskSourceState? saved, Guid revision, bool complete)
    {
        if (complete)
            return TaskSourceStatus.Fresh;
        // A new grant revision starts over, so the previous grant's state doesn't carry over.
        var (status, lastGoodAt) = saved is { } source && source.Revision == revision
            ? (source.Status, source.LastGoodAt) : (TaskSourceStatus.NotRefreshed, null);
        return status switch
        {
            TaskSourceStatus.Reconnect or TaskSourceStatus.OutcomeUnconfirmed => status,
            _ when lastGoodAt is not null => TaskSourceStatus.Stale,
            _ => TaskSourceStatus.Unavailable
        };
    }

    private static void ValidateDraft(TaskDraft draft, TaskDue? previous)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.Title);
        if (draft.Due is { } due && due is not DateDue &&
            !(due is TimedDue timed && previous is { } existing && existing is TimedDue old && timed.At == old.At))
            throw new ArgumentException("Only a date-only due date or an unchanged timed due date can be saved.", nameof(draft));
    }
}
