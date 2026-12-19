namespace TayOs.Models;

public sealed record JobLogEntry(DateTimeOffset Timestamp, int Attempt, string Level, string Message);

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
    DigestMessages,
    AgenticCleanupTurn,
    DigestNews,
    DigestInboxBriefing,
    PrepareBriefingCleanup,
    TriageInbox
}

/// <summary>
/// One turn of a cleanup chat: what the owner asked this time and, oldest first, what they asked earlier in the same
/// chat. Each turn runs as its own job; the agent's earlier replies are never sent back to it.
/// </summary>
public sealed record CleanupChatTurn(string Message, IReadOnlyList<string>? History = null)
{
    public const int MaxMessageLength = 1000;
    public const int MaxHistory = 5;

    /// <summary>Whether the turn fits the limits the queue enforces before it is saved.</summary>
    public bool IsValid => IsValidText(Message) && (History is null || History.Count <= MaxHistory && History.All(IsValidText));

    private static bool IsValidText(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= MaxMessageLength;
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

    /// <summary>
    /// Set by the scheduler's first calendar refresh: the queue rejects it unless this grant revision of the connection has
    /// never refreshed its calendars.
    /// </summary>
    internal Guid? FirstCalendarSyncRevision { get; init; }
    public CalendarChangeRequest? CalendarChange { get; init; }
    public CleanupChatTurn? CleanupChat { get; init; }
    public BriefingCleanupRequest? BriefingCleanup { get; init; }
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
