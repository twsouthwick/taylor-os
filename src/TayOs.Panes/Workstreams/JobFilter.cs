using TayOs.Models;

namespace TayOs.Components.Panes.Workstreams;

/// <summary>A Workstreams rail view.</summary>
public enum JobFilter
{
    All,
    Active,
    Attention,
    Finished,
}

/// <summary>Which jobs each <see cref="JobFilter"/> shows, and its rail label.</summary>
public static class JobFilters
{
    public static IReadOnlyList<JobFilter> Ordered { get; } = [JobFilter.All, JobFilter.Active, JobFilter.Attention, JobFilter.Finished];

    public static bool Matches(this JobFilter filter, WorkItemProgress item) => filter switch
    {
        JobFilter.Active => !item.IsTerminal,
        JobFilter.Attention => item.Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect,
        JobFilter.Finished => item.Status is WorkItemStatus.Completed or WorkItemStatus.Cancelled,
        _ => true,
    };

    public static string Label(this JobFilter filter) => filter switch
    {
        JobFilter.Active => "Active",
        JobFilter.Attention => "Needs attention",
        JobFilter.Finished => "Finished",
        _ => "All jobs",
    };
}
