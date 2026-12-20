using TayOs.Models;

namespace TayOs.Components.Panes.Today;

internal sealed record TodayJobSummary(
    IReadOnlyList<WorkItemProgress> Attention,
    IReadOnlyList<TodayJobSummary.SourcedRecommendation> Recommendations)
{
    public static TodayJobSummary Empty { get; } = new([], []);

    public bool HasContent => Attention.Count > 0 || Recommendations.Count > 0;

    public static TodayJobSummary From(IReadOnlyList<WorkItemProgress> items) => new(
        items.Where(item => item.Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect).ToArray(),
        items.SelectMany(job => job.Recommendations.Select(item => new SourcedRecommendation(item, job)))
            .Take(3)
            .ToArray());

    internal sealed record SourcedRecommendation(RecommendationItem Item, WorkItemProgress Source);
}
