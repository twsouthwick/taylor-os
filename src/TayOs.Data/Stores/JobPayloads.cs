using TayOs.Models;

namespace TayOs.Services;

internal sealed record JobResult(
    IReadOnlyList<TabSummary> Summaries,
    IReadOnlyList<RecommendationItem> Recommendations,
    int SuccessfulSteps,
    int FailedSteps);

// Only these server-created values are persisted. Do not put delegated credentials in job payloads.
// MessageId selects one synced Inbox message of the job's connection; it is checked against the owner's Inbox.
internal sealed record DashboardJobPayload(string Source, string Title, string? Description, string? MessageId = null);
