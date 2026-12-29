using TayOs.Components.Panes.Layout;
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

    internal static string StatusLabel(this AgentRunCallStatus status) =>
        status == AgentRunCallStatus.NotCalled ? "Not called" : status.ToString();

    internal static string StatusId(this AgentRunCallStatus status) =>
        status == AgentRunCallStatus.NotCalled ? "not-called" : status.ToString().ToLowerInvariant();

    internal static StatusTone Tone(this AgentRunCallStatus status) => status switch
    {
        AgentRunCallStatus.Running => StatusTone.Accent,
        AgentRunCallStatus.Completed => StatusTone.Success,
        AgentRunCallStatus.Failed => StatusTone.Danger,
        _ => StatusTone.Neutral
    };
}
