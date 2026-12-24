using TayOs.Tasks;

namespace TayOs.Components.Panes.Tasks;

internal sealed record DueTask(TaskSourceSnapshot Source, TaskListInfo List, TaskItem Item, DateOnly Date, bool Overdue);

/// <summary>Selects the incomplete tasks that are overdue or due today, and the Tasks tab destinations for them.</summary>
internal static class TasksDue
{
    /// <summary>
    /// Date-only due dates keep their calendar date; timed ones are converted to <paramref name="zone"/>. Overdue tasks
    /// come first, then earlier dates, timed tasks before date-only ones on the same day, then title.
    /// </summary>
    public static IReadOnlyList<DueTask> Select(IEnumerable<TaskSourceSnapshot> sources, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        return sources.Where(HasReadableLists)
            .SelectMany(source => source.Lists.SelectMany(list => list.Items
                .Where(item => !item.IsCompleted)
                .Select(item => (Item: item, Date: item.Fields.Due?.InTimeZone(zone)))
                .Where(row => row.Date <= today)
                .Select(row => new DueTask(source, list.List, row.Item, row.Date!.Value, row.Date < today))))
            .OrderBy(task => task.Date)
            .ThenBy(task => task.Item.Fields.Due is TimedDue timed ? timed.At : DateTimeOffset.MaxValue)
            .ThenBy(task => task.Item.Fields.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(task => task.Source.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    /// <summary>Unavailable and reconnect sources keep no lists that can be shown.</summary>
    public static bool HasReadableLists(TaskSourceSnapshot source) =>
        source.Status is not (TaskSourceStatus.Unavailable or TaskSourceStatus.Reconnect);

    public static PaneDestination ListDestination(TaskListKey list) => new(TasksPaneView.PaneId, list.ListId, list.AccountAlias);

    public static PaneDestination TaskDestination(TaskKey task) => ListDestination(task.List) with { ItemId = task.TaskId };

    public static (TaskListKey List, TaskKey? Task)? Parse(PaneDestination? destination) =>
        destination is { PaneId: TasksPaneView.PaneId, Account: { } alias, Section: { } listId }
            ? (new(alias, listId), destination.ItemId is { } taskId ? new(new(alias, listId), taskId) : null)
            : null;
}
