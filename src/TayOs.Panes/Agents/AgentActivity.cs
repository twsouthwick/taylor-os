using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Layout;
using TayOs.Models;

namespace TayOs.Components.Panes.Agents;

public enum AgentActivityKind
{
    Run,
    Session,
}

/// <summary>Which kinds of agent work the Activity list shows.</summary>
public enum AgentActivityType
{
    All,
    Runs,
    Sessions,
}

/// <summary>A summary tile that narrows the Activity list to the work it counts.</summary>
public enum AgentActivityTile
{
    NeedsAttention,
    RunsInProgress,
    LiveSessions,
}

/// <summary>The selected Activity item.</summary>
public readonly record struct AgentActivitySelection(AgentActivityKind Kind, Guid Id);

/// <summary>One agent run or agent session in the Activity list.</summary>
public sealed record AgentActivityItem
{
    private AgentActivityItem(AgentRunSummary? run, CopilotSessionSummary? session)
    {
        Run = run;
        Session = session;
    }

    public static AgentActivityItem For(AgentRunSummary run) => new(run, null);

    public static AgentActivityItem For(CopilotSessionSummary session) => new(null, session);

    public AgentRunSummary? Run { get; }
    public CopilotSessionSummary? Session { get; }

    public AgentActivityKind Kind => Run is null ? AgentActivityKind.Session : AgentActivityKind.Run;
    public Guid Id => Run?.Id ?? Session!.Id;
    public AgentActivitySelection Selection => new(Kind, Id);

    /// <summary>When the work began: a run's queued time or a session's start.</summary>
    public DateTimeOffset StartedAt => Run?.CreatedAt ?? Session!.StartedAt;

    public string Title => Run is { } run ? run.Definition ?? "Unknown definition" : Session!.WorkflowLabel();

    public string Context => Run is { } run
        ? $"Revision {run.Revision ?? "unavailable"} · {run.Trigger ?? "Unknown trigger"}"
        : Session!.JobLabel();

    public string StatusLabel => Run?.StatusLabel() ?? Session!.Status.Label();

    public StatusTone Tone => Run is { } run ? StatusTones.For(run.Status) : Session!.Status.Tone();

    public bool NeedsAttention => Run is { } run
        ? run.Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect
        : Session!.Status == CopilotSessionState.Failed;

    public bool InProgress => Run is { } run ? run.Status is WorkItemStatus.Queued or WorkItemStatus.Running : Session!.IsActive;

    /// <summary>How long the work has run so far, or null for a run that hasn't started.</summary>
    public string? Duration(DateTimeOffset now)
    {
        if (Session is { } session)
        {
            return session.Duration(now);
        }
        var run = Run!;
        return run.StartedAt is { } started
            ? AgentActivityLabels.Elapsed((run.CompletedAt ?? (run.Status is WorkItemStatus.Queued or WorkItemStatus.Running ? now : run.UpdatedAt)) - started)
            : null;
    }
}

public static class AgentActivityLabels
{
    public static IReadOnlyList<AgentActivityType> Types { get; } = [AgentActivityType.All, AgentActivityType.Runs, AgentActivityType.Sessions];

    public static string Label(this AgentActivityType type) => type switch
    {
        AgentActivityType.Runs => "Runs",
        AgentActivityType.Sessions => "Sessions",
        _ => "All activity",
    };

    public static string Label(this AgentActivityKind kind) => kind == AgentActivityKind.Run ? "Run" : "Session";

    public static string Label(this AgentActivityTile tile) => tile switch
    {
        AgentActivityTile.NeedsAttention => "Needs attention",
        AgentActivityTile.RunsInProgress => "Runs in progress",
        _ => "Live sessions",
    };

    /// <summary>The type filter a tile applies with its own narrowing.</summary>
    public static AgentActivityType Type(this AgentActivityTile tile) => tile switch
    {
        AgentActivityTile.RunsInProgress => AgentActivityType.Runs,
        AgentActivityTile.LiveSessions => AgentActivityType.Sessions,
        _ => AgentActivityType.All,
    };

    public static bool Matches(this AgentActivityType type, AgentActivityItem item) => type switch
    {
        AgentActivityType.Runs => item.Kind == AgentActivityKind.Run,
        AgentActivityType.Sessions => item.Kind == AgentActivityKind.Session,
        _ => true,
    };

    public static bool Matches(this AgentActivityTile tile, AgentActivityItem item) => tile switch
    {
        AgentActivityTile.NeedsAttention => item.NeedsAttention,
        _ => tile.Type().Matches(item) && item.InProgress,
    };

    /// <summary>Runs and sessions together, newest first.</summary>
    public static IReadOnlyList<AgentActivityItem> Combine(IEnumerable<AgentRunSummary> runs, IEnumerable<CopilotSessionSummary> sessions) =>
        [.. runs.Select(AgentActivityItem.For).Concat(sessions.Select(AgentActivityItem.For))
            .OrderByDescending(item => item.StartedAt).ThenBy(item => item.Kind).ThenBy(item => item.Id)];

    internal static string Elapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero)
        {
            elapsed = TimeSpan.Zero;
        }
        return elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours}h {elapsed.Minutes:00}m"
            : elapsed.TotalMinutes >= 1 ? $"{elapsed.Minutes}m {elapsed.Seconds:00}s"
            : $"{elapsed.Seconds}s";
    }
}

/// <param name="Attention">Failed or reconnect-required runs and failed sessions.</param>
/// <param name="RunsInProgress">Queued or running runs, or null when runs aren't available.</param>
/// <param name="LiveSessions">Running sessions, or null when sessions aren't available.</param>
public sealed record AgentActivitySummaryData(int Attention, int? RunsInProgress, int? LiveSessions, AgentActivityTile? Active,
    EventCallback<AgentActivityTile> OnSelect, EventCallback OnClear);

/// <param name="Type">The type filter, shown only when both runs and sessions are available.</param>
public sealed record AgentActivityFilterData(AgentActivityType Type, EventCallback<AgentActivityType> OnSelect);

public sealed record AgentActivityListData(IReadOnlyList<AgentActivityItem> Items, DateTimeOffset Now, AgentActivitySelection? Selected,
    EventCallback<AgentActivityItem> OnSelected)
{
    /// <summary>Whether older runs remain to load.</summary>
    public bool HasOlderRuns { get; init; }
    public bool LoadingOlder { get; init; }
    public EventCallback OnLoadOlder { get; init; }
}

public sealed record AgentActivityEmptyDetailData;
