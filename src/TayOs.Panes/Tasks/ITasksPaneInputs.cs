using Microsoft.AspNetCore.Components;
using TayOs.Tasks;

namespace TayOs.Components.Panes.Tasks;

public interface ITasksPaneInputs
{
    Task<TasksPaneData> ReadAsync(CancellationToken ct);
}

public sealed record TasksPaneData(IReadOnlyList<TaskSourceSnapshot> Sources, IReadOnlyList<PaneAccessGap> MissingAccess);

public sealed record TaskAccountGroup(string Alias, string Name, string Status, string? Freshness,
    IReadOnlyList<TaskListSnapshot> Lists, PaneButton Action);

public sealed record TaskListSelectorData(IReadOnlyList<TaskAccountGroup> Accounts, TaskListKey? Selected,
    EventCallback<TaskListKey> Select);

/// <param name="Status">The row's one status or due line, such as "Overdue · Dec 20"; null when there is nothing to say.</param>
public sealed record TaskItemRow(TaskKey Key, string Title, PaneStatus? Status, bool Completed = false);

public sealed record TaskItemListData(string Title, IReadOnlyList<TaskItemRow> Rows, TaskKey? Selected,
    IReadOnlyList<PaneButton> HeaderActions, EventCallback<TaskKey> Open);

public sealed record TaskNotesData(string Title, string Source, string? Notes, PaneStatus Status,
    PaneButton? Action = null, PaneButton? Edit = null)
{
    public Uri? Link { get; init; }
}

public sealed record TaskEditorData(string Title, string Source, TaskDraft Draft, TimeZoneInfo Zone, bool Busy,
    bool SaveDisabled, bool Unconfirmed, EventCallback<TaskDraft> Change, EventCallback Save, EventCallback Close);
