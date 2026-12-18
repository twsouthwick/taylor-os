using TayOs.Models;

namespace TayOs.Components.Panes.Layout;

/// <summary>Colour of a <see cref="StatusChip"/>.</summary>
public enum StatusTone
{
    Neutral,
    Accent,
    Success,
    Warning,
    Danger,
}

public static class StatusTones
{
    /// <summary>The chip colour for a job status, so every pane shows job states the same way.</summary>
    public static StatusTone For(WorkItemStatus status) => status switch
    {
        WorkItemStatus.Running => StatusTone.Accent,
        WorkItemStatus.Completed => StatusTone.Success,
        WorkItemStatus.Reconnect => StatusTone.Warning,
        WorkItemStatus.Failed => StatusTone.Danger,
        _ => StatusTone.Neutral,
    };
}
