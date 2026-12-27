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
    /// A failed repeatable job, such as a refresh, stops needing attention once a later run of the same job completes or
    /// fails in its place. Jobs that can't be replayed stay until the owner handles them.
    /// </summary>
    private static bool IsSuperseded(WorkItemProgress failed, IReadOnlyList<WorkItemProgress> items) =>
        failed.ReplaySafe && items.Any(item => !ReferenceEquals(item, failed) && item.Id != failed.Id && item.ReplaySafe
            && item.UpdatedAt > failed.UpdatedAt && (item.Status == WorkItemStatus.Completed || NeedsAttention(item))
            && item.Kind == failed.Kind && item.ConnectionAlias == failed.ConnectionAlias
            && item.Source == failed.Source && item.Title == failed.Title);

    internal sealed record SourcedRecommendation(RecommendationItem Item, WorkItemProgress Source);
}
