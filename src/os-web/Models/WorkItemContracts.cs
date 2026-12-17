namespace TayOs.Models;

public enum WorkItemStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    Cancelled,
    Reconnect
}

public enum JobKind
{
    AnalyzeDashboard,
    SyncInbox,
    SyncCalendar,
    ClassifyMessages,
    BuildCleanupPreview,
    ApplyCleanupPlan,
    SummarizeMessages
}

public enum DashboardWorkItemState
{
    Queued = WorkItemStatus.Queued,
    Running = WorkItemStatus.Running,
    Completed = WorkItemStatus.Completed,
    Failed = WorkItemStatus.Failed
}

public record TabSummary(
    string Id,
    string Title,
    string Value,
    string? Description = null,
    string Source = "dashboard");

public record SummaryItem(
    string Id,
    string Title,
    string Value,
    string? Description = null,
    string Source = "dashboard")
    : TabSummary(Id, Title, Value, Description, Source);

public record RecommendationItem(
    string Id,
    string Title,
    string Description,
    int Priority = 0,
    string Source = "dashboard");

public record DashboardRecommendation(
    string Id,
    string Title,
    string Description,
    int Priority = 0,
    string Source = "dashboard")
    : RecommendationItem(Id, Title, Description, Priority, Source);

public sealed record TabWorkRequest(
    string Id,
    string Source,
    string Title,
    string? Description = null,
    string? Detail = null,
    JobKind Kind = JobKind.AnalyzeDashboard,
    string? ConnectionAlias = null,
    Guid? PreviewJobId = null);

public sealed record WorkItemProgress(
    string Id,
    string Source,
    string Title,
    WorkItemStatus Status,
    int PercentComplete,
    string Message,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<TabSummary> Summaries,
    IReadOnlyList<RecommendationItem> Recommendations,
    JobKind Kind = JobKind.AnalyzeDashboard,
    string? ConnectionAlias = null,
    bool CancelRequested = false,
    bool ReplaySafe = false,
    int SuccessfulSteps = 0,
    int FailedSteps = 0)
{
    public string StatusLabel => Status switch
    {
        WorkItemStatus.Queued => "Queued",
        WorkItemStatus.Running => "Running",
        WorkItemStatus.Completed => "Completed",
        WorkItemStatus.Failed => "Failed",
        _ => Status.ToString()
    };

    public bool IsTerminal => Status is not (WorkItemStatus.Queued or WorkItemStatus.Running);
    public bool CanCancel => !IsTerminal && !CancelRequested;
    public bool CanRetry => ReplaySafe && Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect;
}
