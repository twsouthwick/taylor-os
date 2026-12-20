using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.CopilotSessions;

public enum CopilotSessionState
{
    Running,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>One Copilot session a job attempt ran, with the job it belongs to.</summary>
/// <param name="JobTitle">The linked job's title, or null when the job can't be read.</param>
/// <param name="Workflow">The linked job's kind, or null when the job can't be read.</param>
public sealed record CopilotSessionSummary(
    Guid Id,
    string JobId,
    string? JobTitle,
    JobKind? Workflow,
    int Attempt,
    string Agent,
    string? Model,
    CopilotSessionState Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt)
{
    public bool IsActive => Status == CopilotSessionState.Running;
}

public enum CopilotSessionEntryKind
{
    UserMessage,
    AssistantMessage,
    ToolCall,
    ToolResult,
    ToolFailed,
    RunFailed,
    ContentOmitted,
}

/// <summary>
/// One session event, already redacted when it was saved. <paramref name="Text"/> is untrusted: even when parsed as
/// tool JSON, the pane renders its content only as encoded text.
/// </summary>
/// <param name="Text">The message, tool arguments or result as JSON text, or an error or omission code.</param>
/// <param name="Readable">False when the saved event can no longer be read.</param>
public sealed record CopilotSessionEntry(
    long Sequence,
    CopilotSessionEntryKind Kind,
    DateTimeOffset Timestamp,
    string? Tool = null,
    string? Text = null,
    bool Readable = true);

/// <summary>The session and a page of its events in sequence order.</summary>
/// <param name="HasMore">Whether more events were already saved after this page.</param>
public sealed record CopilotSessionEventPage(CopilotSessionSummary Session, IReadOnlyList<CopilotSessionEntry> Entries, bool HasMore);

/// <summary>Reads the current user's Copilot sessions. Another owner's session is reported as not found.</summary>
public interface ICopilotSessionsPaneSource
{
    /// <summary>The owner's most recent sessions.</summary>
    Task<IReadOnlyList<CopilotSessionSummary>> ListAsync(CancellationToken ct);

    /// <summary>
    /// The session and up to <paramref name="limit"/> of its events after <paramref name="afterSequence"/>, or null when
    /// the owner has no such session.
    /// </summary>
    Task<CopilotSessionEventPage?> ReadAsync(Guid sessionId, long afterSequence, int limit, CancellationToken ct);

    /// <summary>The owner-authenticated JSONL download of the session's events recorded so far.</summary>
    string DownloadUrl(Guid sessionId);
}

/// <summary>A Copilot sessions rail view.</summary>
public enum CopilotSessionFilter
{
    All,
    Running,
    Completed,
    Failed,
    Cancelled,
}

public static class CopilotSessionLabels
{
    public static IReadOnlyList<CopilotSessionFilter> Filters { get; } =
        [CopilotSessionFilter.All, CopilotSessionFilter.Running, CopilotSessionFilter.Completed, CopilotSessionFilter.Failed,
         CopilotSessionFilter.Cancelled];

    public static bool Matches(this CopilotSessionFilter filter, CopilotSessionSummary session) => filter switch
    {
        CopilotSessionFilter.Running => session.Status == CopilotSessionState.Running,
        CopilotSessionFilter.Completed => session.Status == CopilotSessionState.Completed,
        CopilotSessionFilter.Failed => session.Status == CopilotSessionState.Failed,
        CopilotSessionFilter.Cancelled => session.Status == CopilotSessionState.Cancelled,
        _ => true,
    };

    public static string Label(this CopilotSessionFilter filter) => filter switch
    {
        CopilotSessionFilter.All => "All sessions",
        CopilotSessionFilter.Running => "Active",
        _ => filter.ToString(),
    };

    /// <summary>Active sessions first, then the most recently started.</summary>
    public static IReadOnlyList<CopilotSessionSummary> Ordered(IEnumerable<CopilotSessionSummary> sessions) =>
        [.. sessions.OrderByDescending(s => s.IsActive).ThenByDescending(s => s.StartedAt).ThenBy(s => s.Id)];

    public static string Label(this CopilotSessionState status) => status == CopilotSessionState.Running ? "Active" : status.ToString();

    public static StatusTone Tone(this CopilotSessionState status) => status switch
    {
        CopilotSessionState.Running => StatusTone.Accent,
        CopilotSessionState.Completed => StatusTone.Success,
        CopilotSessionState.Failed => StatusTone.Danger,
        _ => StatusTone.Neutral,
    };

    public static string WorkflowLabel(this CopilotSessionSummary session) =>
        session.Workflow is { } kind ? Words(kind.ToString()) : session.Agent;

    public static string JobLabel(this CopilotSessionSummary session) =>
        session.JobTitle is { Length: > 0 } title ? title : "Job details unavailable";

    public static string Duration(this CopilotSessionSummary session, DateTimeOffset now)
    {
        var elapsed = (session.EndedAt ?? now) - session.StartedAt;
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }

        return elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours}h {elapsed.Minutes:00}m"
            : elapsed.TotalMinutes >= 1 ? $"{elapsed.Minutes}m {elapsed.Seconds:00}s"
            : $"{elapsed.Seconds}s";
    }

    public static string Label(this CopilotSessionEntry entry) => entry.Kind switch
    {
        CopilotSessionEntryKind.UserMessage => "Prompt",
        CopilotSessionEntryKind.AssistantMessage => "Reply",
        CopilotSessionEntryKind.ToolCall => $"Tool call · {entry.Tool}",
        CopilotSessionEntryKind.ToolResult => $"Tool result · {entry.Tool}",
        CopilotSessionEntryKind.ToolFailed => $"Tool failed · {entry.Tool}",
        CopilotSessionEntryKind.RunFailed => "Run failed",
        _ => "Content omitted",
    };

    private static string Words(string pascal)
    {
        var builder = new System.Text.StringBuilder(pascal.Length + 4);
        foreach (var c in pascal)
        {
            if (char.IsUpper(c) && builder.Length > 0)
            {
                builder.Append(' ').Append(char.ToLowerInvariant(c));
            }
            else
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
    }
}
