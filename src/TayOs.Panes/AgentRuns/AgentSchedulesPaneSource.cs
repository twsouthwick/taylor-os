namespace TayOs.Components.Panes.AgentRuns;

public interface IAgentSchedulesPaneSource
{
    Task<AgentSchedulesPage> LoadAsync(CancellationToken ct);
    Task<AgentSchedulePreview> PreviewAsync(string cron, string timeZone, CancellationToken ct);
    Task SaveAsync(AgentScheduleDraft draft, CancellationToken ct);
    Task EnableAsync(Guid id, int revision, bool approved, CancellationToken ct);
    Task PauseAsync(Guid id, int revision, CancellationToken ct);
    Task RemoveAsync(Guid id, int revision, CancellationToken ct);
}

public sealed record AgentSchedulesPage(IReadOnlyList<AgentScheduleCard> Schedules, IReadOnlyList<ScheduleAgentChoice> Agents,
    IReadOnlyList<string> TimeZones, string? RunBlocked);

/// <summary>An agent that can be scheduled. Built-in agents list their sources; private agents use their saved sources.</summary>
public sealed record ScheduleAgentChoice(string Key, string Title, IReadOnlyList<BuiltInSourceChoice> Sources);

public sealed record AgentScheduleDraft(Guid? Id, int? Revision, string AgentKey, string Cron, string TimeZone,
    IReadOnlyDictionary<string, string> Sources);

/// <param name="Upcoming">The next local times, with offsets, the schedule runs or would run once enabled.</param>
public sealed record AgentScheduleCard(AgentScheduleDraft Draft, string AgentTitle, bool Enabled, IReadOnlyList<string> Upcoming,
    string? LastDispatch, Guid? LastRunId, string? Error);

public sealed record AgentSchedulePreview(IReadOnlyList<string> Upcoming, string? Error);

public sealed class AgentSchedulePaneException(string message) : Exception(message);
