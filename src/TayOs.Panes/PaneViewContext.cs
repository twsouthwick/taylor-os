using Microsoft.AspNetCore.Components;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes;

public sealed record PaneViewContext(
    IReadOnlyList<WorkItemProgress> WorkItems,
    string? AccountsOutcome,
    EventCallback<WorkItemProgress> Cancel,
    EventCallback<WorkItemProgress> Retry,
    EventCallback JobsChanged = default,
    Func<string, CancellationToken, Task<IReadOnlyList<JobLogEntry>?>>? ReadJobLog = null);

public abstract class PaneComponent : ComponentBase
{
    [Parameter, EditorRequired]
    public PaneViewContext Context { get; set; } = default!;

    [CascadingParameter]
    public PaneNavigation? Navigation { get; set; }

    [CascadingParameter]
    protected ICurrentUser? CurrentUser { get; set; }

    protected TayOsUser User => CurrentUser?.User
        ?? throw new UnauthorizedAccessException("A signed-in Taylor OS owner is required.");
}
