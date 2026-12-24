using Microsoft.AspNetCore.Components;
using TayOs.Models;

namespace TayOs.Components.Panes.Workstreams;

public sealed record JobRailData(IReadOnlyList<WorkItemProgress> Items, JobFilter Filter, EventCallback<JobFilter> FilterChanged);

public sealed record JobListData(IReadOnlyList<WorkItemProgress> Items, string? SelectedId, EventCallback<WorkItemProgress> OnSelected);

public sealed record JobDetailData(
    WorkItemProgress? Item,
    EventCallback<WorkItemProgress> OnCancel,
    EventCallback<WorkItemProgress> OnRetry,
    Func<string, CancellationToken, Task<IReadOnlyList<JobLogEntry>?>>? ReadJobLog,
    PaneCardActions? CardActions = null,
    bool HasSelection = false,
    bool Loading = false);
