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
    EmbedMessages,
    SyncCalendar,
    ClassifyMessages,
    BuildCleanupPreview,
    ApplyCleanupPlan,
    SummarizeMessages,
    RefreshNews,
    PreviewCalendarChanges,
    ApplyCalendarChanges,
    DigestMessages
}

// TabSummary and RecommendationItem are serialized into the persisted Jobs.Result JSON, so their
// shapes are stored-data contracts as well as dashboard contracts.
public record TabSummary(
    string Id,
    string Title,
    string Value,
    string? Description = null,
    string Source = "dashboard");

public record RecommendationItem(
    string Id,
    string Title,
    string Description,
    int Priority = 0,
    string Source = "dashboard");

public sealed record TabWorkRequest(
    string Id,
    string Source,
    string Title,
    string? Description = null,
    string? Detail = null,
    JobKind Kind = JobKind.AnalyzeDashboard,
    string? ConnectionAlias = null,
    Guid? PreviewJobId = null,
    string? MessageId = null,
    bool Thread = false,
    string? ConfirmationDigest = null)
{
    internal DateTimeOffset? ScheduledNewsDueBeforeUtc { get; init; }
    public CalendarChangeRequest? CalendarChange { get; init; }
}

// A dashboard projection of a persisted Job; it is not stored itself.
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
    public DateTimeOffset? CalendarPreviewExpires { get; init; }
    public Guid? ConfirmedCalendarPreviewId { get; init; }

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
