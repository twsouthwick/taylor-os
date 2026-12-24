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

public sealed record TaskNotesData(string Title, string Source, string? Notes);
