using System.Text.Json.Serialization;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record JobResult(
    IReadOnlyList<TabSummary> Summaries,
    IReadOnlyList<RecommendationItem> Recommendations,
    int SuccessfulSteps,
    int FailedSteps)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CalendarChangePlan? CalendarPlan { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NewsGroupedDigest? NewsDigest { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InboxBriefing? InboxBriefing { get; init; }
}

// Only these server-created values are persisted. Do not put delegated credentials in job payloads.
// MessageId selects one synced Inbox message of the job's connection; it is checked against the owner's Inbox and is
// omitted when unset, so other dashboard jobs keep their payload shape. Thread widens a selected message to its synced
// thread and is likewise omitted when false.
internal sealed record DashboardJobPayload(string Source, string Title, string? Description,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MessageId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Thread = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CalendarChangeRequest? CalendarChange { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? CalendarPreviewId { get; init; }

    /// <summary>An AgenticCleanupTurn's request: the owner's own words, validated by the queue. Never mail content.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CleanupChatTurn? CleanupChat { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BriefingCleanupRequest? BriefingCleanup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? InboxTriageConsentId { get; init; }
}
