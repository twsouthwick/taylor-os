using TayOs.Models;
using TayOs.Services;

namespace TayOs.Tasks;

public sealed record TaskListKey(string AccountAlias, string ListId);
public sealed record TaskKey(TaskListKey List, string TaskId);

public sealed record DateDue(DateOnly Date);
public sealed record TimedDue(DateTimeOffset At);
public union TaskDue(DateDue, TimedDue)
{
    public DateOnly InTimeZone(TimeZoneInfo zone) => this switch
    {
        DateDue date => date.Date,
        TimedDue timed => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timed.At, zone).DateTime),
        _ => throw new InvalidOperationException("A task due date must have a value.")
    };
}

public sealed record TaskDraft(string Title, string? Notes, TaskDue? Due);
public sealed record TaskListInfo(TaskListKey Key, string Name);
public sealed record TaskItem(TaskKey Key, TaskDraft Fields, bool IsCompleted, string Version)
{
    /// <summary>Optional provider-reported priority on a scale of 1 (highest) to 9 (lowest).</summary>
    public int? Priority { get; init; }

    /// <summary>Optional HTTPS link to the task in its original source.</summary>
    public Uri? Link
    {
        get;
        init
        {
            if (value is not null && (!value.IsAbsoluteUri || value.Scheme != Uri.UriSchemeHttps
                || value.Host.Length == 0 || value.UserInfo.Length != 0))
                throw new ArgumentException("A task link must be an absolute HTTPS URI without credentials.", nameof(value));
            field = value;
        }
    }
}

public sealed record TaskConflict(TaskItem Current);
public sealed record TaskAccessLost(bool Reconnect);
public union TaskWriteResult(TaskItem, TaskConflict, TaskAccessLost);

/// <summary>Returns complete lists and tasks within the source's defined limits, or throws without returning partial data.</summary>
public interface ITaskReadFeature
{
    /// <summary>Whether these items may be copied into durable outputs that outlive access to the live source.</summary>
    bool CanArchive => true;

    Task<IReadOnlyList<TaskListInfo>> ListListsAsync(CancellationToken ct);
    Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskListKey list, CancellationToken ct);
}

public interface ITaskWriteFeature
{
    /// <summary>Renews credentials, if necessary, before the module takes the owner lock.</summary>
    Task<IPreparedTaskWrite> PrepareAsync(CancellationToken ct);
}

/// <summary>
/// Each call makes exactly one provider write, with no token refresh or retry. Return a conflict for
/// 409/412 and access lost for 401/403; throw on other failures. Use the current item's version as
/// the provider precondition where supported. Edit only changed fields and never resend an unchanged timed due date.
/// </summary>
public interface IPreparedTaskWrite
{
    Task<TaskWriteResult> CreateAsync(TaskListKey list, TaskDraft draft, CancellationToken ct);
    Task<TaskWriteResult> EditAsync(TaskItem current, TaskDraft updated, CancellationToken ct);
    Task<TaskWriteResult> SetCompletedAsync(TaskItem current, bool completed, CancellationToken ct);
}

public enum TaskSourceStatus
{
    NotRefreshed,
    Fresh,
    Stale,
    Unavailable,
    Reconnect,
    OutcomeUnconfirmed
}

public sealed record TaskListSnapshot(TaskListInfo List, IReadOnlyList<TaskItem> Items);

/// <summary>A snapshot and write target tied to the owner and grant revision that produced it.</summary>
public sealed record TaskSourceKey(Guid OwnerId, string AccountAlias, Guid Revision);

public sealed record TaskSourceSnapshot(TaskSourceKey Source, string DisplayName, bool HasWriteGrant,
    TaskSourceStatus Status, DateTimeOffset? LastGoodAt, IReadOnlyList<TaskListSnapshot> Lists)
{
    public bool CanArchive { get; init; } = true;
    public bool CanChangeAccess { get; init; } = true;
    /// <summary>Whether the provider offers no task write access, regardless of the account's grant.</summary>
    public bool IsReadOnlySource { get; init; }
}

public interface ITaskSnapshots
{
    Task<IReadOnlyList<TaskSourceSnapshot>> ReadAsync(CancellationToken ct);
}

public sealed record TaskSnapshotChanged;
public sealed record TaskOutcomeUnconfirmed;
public sealed record TaskWriteUnavailable;
public union TaskMutationResult(TaskItem, TaskConflict, TaskAccessLost, TaskSnapshotChanged, TaskOutcomeUnconfirmed, TaskWriteUnavailable);

/// <summary>User-initiated writes only. A caller must never automatically replay an unconfirmed outcome.</summary>
public interface ITaskMutations
{
    Task<TaskMutationResult> CreateAsync(TaskSourceKey source, TaskListKey list, TaskDraft draft, CancellationToken ct);
    Task<TaskMutationResult> EditAsync(TaskSourceKey source, TaskKey task, string version, TaskDraft updated, CancellationToken ct);
    Task<TaskMutationResult> SetCompletedAsync(TaskSourceKey source, TaskKey task, string version, bool completed, CancellationToken ct);
}

/// <summary>The user's saved Tasks snapshots and writes, which the Tasks module adds to the user. Read it with <c>user.Tasks</c>.</summary>
public interface IUserTasks
{
    ITaskSnapshots Snapshots { get; }
    ITaskMutations Mutations { get; }
}

public static class TaskUserExtensions
{
    extension(ITayOsUser user)
    {
        public IUserTasks Tasks => user.Features.Get<IUserTasks>()
            ?? throw new InvalidOperationException("Tasks aren't available for this user.");
    }
}

public enum TaskWriteAction { Create, Edit, Complete, Reopen }

public sealed record TaskWriteRequest(TaskSourceKey Source, TaskListKey List, TaskWriteAction Action,
    TaskDraft? Draft = null, string? TaskId = null, string? Version = null);

public static class TaskJobKinds
{
    public static JobKind Refresh { get; } = new("RefreshTasks");
    public static JobKind Write { get; } = new("WriteTask");
    public const string WriteConflict = "task_conflict";
    public const string WriteUnconfirmed = "task_write_unconfirmed";
}

public static class TaskChangeTopics
{
    public static ChangeTopic Sources(string? accountAlias = null) => new("tasks.sources", accountAlias);
}
