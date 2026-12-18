using TayOs.Models;

namespace TayOs.Components.Panes.Overview;

/// <summary>One KPI card on the Overview pane.</summary>
public sealed record OverviewMetricData(string Label, int Value, string Detail, string Status);

/// <summary>A Copilot recommendation and the job that produced it.</summary>
public sealed record SourcedRecommendation(RecommendationItem Item, WorkItemProgress Source);

/// <summary>Everything the Overview pane shows, derived from the owner's jobs.</summary>
public sealed record OverviewSummary(
    IReadOnlyList<OverviewMetricData> Metrics,
    int BacklogPercent,
    IReadOnlyList<WorkItemProgress> Attention,
    IReadOnlyList<SourcedRecommendation> Recommendations)
{
    public const int RecommendationLimit = 3;

    public static OverviewSummary From(IReadOnlyList<WorkItemProgress> items)
    {
        var queued = items.Count(item => item.Status == WorkItemStatus.Queued);
        var attention = items.Where(NeedsAttention).ToArray();
        return new(
            [
                new("Queued", queued, "Waiting to run", "queued"),
                new("Running", items.Count(item => item.Status == WorkItemStatus.Running), "Active now", "running"),
                new("Needs attention", attention.Length, "Failed or needs reconnecting", "attention"),
                new("Completed", items.Count(item => item.Status == WorkItemStatus.Completed), "Recent jobs", "completed"),
            ],
            Math.Clamp(queued * 25, 0, 100),
            attention,
            items.SelectMany(item => item.Recommendations.Select(recommendation => new SourcedRecommendation(recommendation, item)))
                .Take(RecommendationLimit)
                .ToArray());
    }

    public static bool NeedsAttention(WorkItemProgress item) => item.Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect;
}
