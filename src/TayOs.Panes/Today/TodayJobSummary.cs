using TayOs.Models;

namespace TayOs.Components.Panes.Today;

internal sealed record TodayJobSummary(
    IReadOnlyList<WorkItemProgress> Attention,
    IReadOnlyList<TodayJobSummary.SourcedRecommendation> Recommendations)
{
    public bool HasContent => Attention.Count > 0 || Recommendations.Count > 0;

    public static TodayJobSummary From(IReadOnlyList<WorkItemProgress> items) => new(
        items.Where(item => NeedsAttention(item) && !IsSuperseded(item, items)).ToArray(),
        items.SelectMany(job => job.Recommendations.Select(item => new SourcedRecommendation(item, job)))
            .ToArray());

    private static bool NeedsAttention(WorkItemProgress item) => item.Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect;

    /// <summary>
    /// A failed job that repeats owner-declared work, such as a refresh, stops needing attention once a later run of the
    /// same work finishes in its place. Other jobs stay until the owner handles them.
    /// </summary>
    private static bool IsSuperseded(WorkItemProgress failed, IReadOnlyList<WorkItemProgress> items) =>
        failed.RepeatScope is { } scope && items.Any(item => item.Id != failed.Id && item.RepeatScope == scope
            && item.UpdatedAt > failed.UpdatedAt && (item.Status == WorkItemStatus.Completed || NeedsAttention(item)));

    internal sealed record SourcedRecommendation(RecommendationItem Item, WorkItemProgress Source);
}
