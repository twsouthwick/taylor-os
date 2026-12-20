using TayOs.Models;

namespace TayOs.Components.Panes.AgentRuns;

public static class AgentRunLabels
{
    public static string StatusLabel(this AgentRunSummary run) => run.Status switch
    {
        WorkItemStatus.Queued or WorkItemStatus.Running when run.CancelRequested => "Cancelling",
        WorkItemStatus.Reconnect => "Reconnect required",
        _ => run.Status.ToString()
    };
}
