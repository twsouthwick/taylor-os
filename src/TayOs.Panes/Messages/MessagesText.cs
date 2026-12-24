using System.Globalization;
using TayOs.Services;

namespace TayOs.Components.Panes.Messages;

/// <summary>User-facing text for the Messages pane, shared by its components.</summary>
public static class MessagesText
{
    public static string Subject(string? subject) => string.IsNullOrWhiteSpace(subject) ? "(No subject)" : subject;

    public static string Describe(PaneMessageConnection connection) => $"{connection.DisplayName} ({connection.Source})";

    public static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    public static string Days(TimeSpan window) => Count(Math.Max(1, (int)Math.Round(window.TotalDays)), "day");

    public static string Ago(DateTimeOffset now, DateTimeOffset instant)
    {
        var elapsed = now - instant;
        return elapsed < TimeSpan.FromMinutes(1) ? "just now"
            : elapsed < TimeSpan.FromHours(1) ? $"{Count((int)elapsed.TotalMinutes, "minute")} ago"
            : elapsed < TimeSpan.FromDays(1) ? $"{Count((int)elapsed.TotalHours, "hour")} ago"
            : $"{Count((int)elapsed.TotalDays, "day")} ago";
    }

    public static string Source(PaneMessageThread thread, PaneMessageConnection? connection) =>
        $"{thread.Source}{(connection is null ? "" : $" · {connection.DisplayName}")}";

    public static string Facts(PaneMessageThread thread) =>
        $"{Count(thread.ParticipantCount, "participant")} · {Count(thread.MessageCount, "message")}";

    /// <summary>Why a message shows its preview instead of its full text.</summary>
    public static string PreviewLabel(PaneMessageBodyState state) => state switch
    {
        PaneMessageBodyState.Pending => "Full text not saved yet. Showing a preview.",
        PaneMessageBodyState.Failed => "The full text couldn't be read. Showing a preview.",
        _ => "The full text isn't available. Showing a preview."
    };

    public static string AskedOf(PaneActionAssignee assignee) => assignee switch
    {
        PaneActionAssignee.Me => "Asked of you",
        PaneActionAssignee.Other => "Asked of someone else",
        _ => "Who it's asked of isn't stated"
    };

    public static string DueDate(DateOnly due) => due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string DueLabel(DateOnly due) => $"Due {due.ToString("ddd, MMM d, yyyy", CultureInfo.InvariantCulture)}";
}
