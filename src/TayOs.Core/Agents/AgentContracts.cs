using TayOs.Cards;
using TayOs.Models;

namespace TayOs.Services.Agents;

public static class AgentJobKinds
{
    public static readonly JobKind Run = new("RunAgent");

    /// <summary>Reviews an unsaved private agent draft's text and proposes wording changes. It never runs the agent.</summary>
    public static readonly JobKind ReviewDefinition = new("ReviewAgentDefinition");
}

/// <summary>The stores and catalog that the Agents module binds to an opened user.</summary>
public interface IUserAgents
{
    IAgentRunHistory History { get; }
    IBuiltInAgents BuiltIn { get; }
    IPrivateAgents PrivateAgents { get; }
    IAgentSchedules Schedules { get; }
}

public static class AgentUserExtensions
{
    extension(ITayOsUser user)
    {
        public IUserAgents Agents => user.Features.Get<IUserAgents>()
            ?? throw new InvalidOperationException("Agents isn't available for this user.");
    }
}

/// <summary>The current owner's agent runs, including module workflows, newest first.</summary>
public interface IAgentRunHistory
{
    Task<AgentRunPage> ListAsync(long? beforeSequence, CancellationToken ct);
    Task<AgentRunDetail?> ReadAsync(Guid id, CancellationToken ct);
    Task<bool> CancelAsync(Guid id, CancellationToken ct);
}

public sealed record AgentRunPage(IReadOnlyList<AgentRunSummary> Runs, long? NextCursor);

public sealed record AgentRunSummary(Guid Id, string? Definition, string? Revision, string? Trigger,
    WorkItemStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt, bool CancelRequested, string Message)
{
    public bool CanCancel => !CancelRequested && Status is WorkItemStatus.Queued or WorkItemStatus.Running;
}

public sealed record AgentRunDetail(AgentRunSummary Run, AgentRunResult? Result, AgentRunResult? LastSuccessful)
{
    public AgentRunNode? Tree { get; init; }
}

public enum AgentRunCallStatus { Queued, Running, Completed, Failed, NotCalled, Cancelled }

/// <summary>A node in the run's pinned definition, independent of the current catalog.</summary>
public sealed record AgentRunNode(int Id, string Title, bool BuiltIn, string? Revision, AgentRunCallStatus Status)
{
    public bool Working { get; init; }
    public IReadOnlyList<AgentRunCall> Calls { get; init; } = [];
    public IReadOnlyList<AgentRunNode> Children { get; init; } = [];
}

public sealed record AgentRunCall(AgentRunCallStatus Status, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
    int? SourceCount)
{
    public int? ToolCalls { get; init; }
    public IReadOnlyList<SourceAttribution> Sources { get; init; } = [];
    public string? OutputExcerpt { get; init; }
}

public sealed record AgentRunResult(string Revision, DateTimeOffset? CompletedAt, string? Text, IReadOnlyList<SourceAttribution> Sources)
{
    public IReadOnlyList<string> SourceStatuses { get; init; } = [];

    /// <summary>The validated card for a definition that opted in to card output.</summary>
    public Card? Card { get; init; }

    /// <summary>The definition opted in to card output, but the card failed validation, so only the text is shown.</summary>
    public bool CardUnavailable { get; init; }
}

/// <summary>The built-in agents the current owner can start, with their selectable sources.</summary>
public interface IBuiltInAgents
{
    Task<BuiltInAgentsPage> LoadAsync(CancellationToken ct);
    /// <summary>Changes only the owner's My agents list. Returns a user-facing error, or null on success.</summary>
    Task<string?> SetHiddenAsync(string id, string version, bool hidden, CancellationToken ct);
    Task<BuiltInAgentStart> StartAsync(string id, string version, IReadOnlyDictionary<string, string> selections,
        bool approved, CancellationToken ct);
}

public sealed record BuiltInAgentsPage(IReadOnlyList<BuiltInAgentCard> Agents, string? RunBlocked);

public sealed record BuiltInAgentCard(string Id, string Version, string Title, string Description,
    IReadOnlyList<BuiltInSourceChoice> Sources, int MinimumSources)
{
    public bool StartsOutsideCatalog { get; init; }
    public bool Hidden { get; init; }
    public string? Fingerprint { get; init; }
    public string? UpdateVersion { get; init; }
}

public sealed record BuiltInSourceChoice(string Id, string Label, string Description, bool Required,
    IReadOnlyList<BuiltInSourceOption> Options, string? EmptyHint = null, bool IsNamed = false);

public sealed record BuiltInSourceOption(string Value, string Label)
{
    public bool Disabled { get; init; }
}

public sealed record BuiltInAgentStart(Guid? RunId, string? Error);

/// <summary>Starts a module's agent workflow from that module's own entry point, such as the News digest.</summary>
public interface IAgentWorkflowEntryPoints
{
    /// <summary>
    /// Queues the workflow registered for <paramref name="kind"/>, or returns why it can't start. Returns null when no
    /// workflow is registered for that kind.
    /// </summary>
    Task<AgentWorkflowStart?> StartAsync(JobKind kind, CancellationToken ct);
}

public sealed record AgentWorkflowStart(WorkItemProgress? Job, string? Error);

/// <summary>The current owner's private agents.</summary>
public interface IPrivateAgents
{
    Task<PrivateAgentsPage> LoadAsync(CancellationToken ct);
    Task<PrivateAgentDraft> PrepareCopyAsync(BuiltInAgentCopy copy, CancellationToken ct);
    Task SaveAsync(PrivateAgentDraft draft, CancellationToken ct);
    Task ArchiveAsync(Guid id, int revision, CancellationToken ct);
    Task<Guid> StartAsync(Guid id, int revision, bool approved, CancellationToken ct);

    /// <summary>
    /// Queues a review of the draft's text: its name, instructions, output choice and tool and source labels. It sends no
    /// source data and needs the owner's explicit approval to use hosted inference. The draft itself isn't saved.
    /// </summary>
    Task<PrivateAgentReview> ReviewAsync(PrivateAgentDraft draft, bool approved, CancellationToken ct);

    /// <summary>The owner's review and its validated proposals, or null when it doesn't exist or belongs to someone else.</summary>
    Task<PrivateAgentReview?> ReadReviewAsync(Guid id, CancellationToken ct);
}

/// <summary>
/// A review of a private agent draft. <see cref="Reviewed"/> is the draft as it was sent, so an editor can tell whether its
/// current draft has changed since. Proposals and notes are validated, untrusted model text.
/// </summary>
public sealed record PrivateAgentReview(Guid Id, PrivateAgentDraft Reviewed, WorkItemProgress Progress)
{
    public IReadOnlyList<PrivateAgentProposal> Proposals { get; init; } = [];

    /// <summary>Suggestions outside the editable text, such as tools or sources. They're never applied.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>Why the review has no usable result, such as a failed job or an unreadable saved review.</summary>
    public string? Error { get; init; }
}

public enum PrivateAgentReviewField
{
    Title = 1,
    Instructions,
    SubagentDescription
}

/// <summary>A proposed replacement for one field of the reviewed draft. <see cref="Subagent"/> names the subagent it changes.</summary>
public sealed record PrivateAgentProposal(PrivateAgentReviewField Field, string? Subagent, string Reason, string Before, string After);

public sealed record BuiltInAgentCopy(string Id, string Version, IReadOnlyDictionary<string, string> Sources);

public sealed record PrivateAgentsPage(IReadOnlyList<PrivateAgentCard> Agents, IReadOnlyList<PrivateAgentToolChoice> Tools,
    string? RunBlocked)
{
    public IReadOnlyList<BuiltInAgentCard> BuiltInAgents { get; init; } = [];
}

public sealed record PrivateAgentCard(PrivateAgentDraft Draft, bool Archived, IReadOnlyList<string> UnavailableTools)
{
    public IReadOnlyList<AgentSubagentState> Subagents { get; init; } = [];
    public IReadOnlyList<AgentApprovalNode> ApprovalNodes { get; init; } = [];
    public IReadOnlyList<string> ArchiveDependents { get; init; } = [];
    public bool NeedsReview => Subagents.Any(pin => pin.Status == AgentSubagentStatus.NeedsReview);
    /// <summary>Whether this agent or any of its pinned subagents can view images during a run.</summary>
    public bool ViewsImages { get; init; }
}

/// <summary>One occurrence of an agent in approval order, identified by the path of pinned function names from the root.</summary>
public sealed record AgentApprovalNode(string Path, string Title, string Revision, IReadOnlyList<AgentSelectedSource> Sources);

public sealed record AgentSelectedSource(string ToolId, string ToolLabel, string Label);

public sealed record PrivateAgentDraft(Guid? Id, int? Revision, string Title, string Instructions, IReadOnlyList<PrivateAgentToolDraft> Tools)
{
    public const int MaxDirectSubagents = 5;

    /// <summary>Whether runs ask for an Adaptive Card result instead of plain text.</summary>
    public bool CardOutput { get; init; }
    public IReadOnlyList<AgentSubagentDraft> Subagents { get; init; } = [];
}

/// <summary>A private revision uses a <c>private:&lt;id&gt;</c> key; a built-in version also requires a fingerprint and its sources.</summary>
public sealed record AgentSubagentDraft(string FunctionName, string Description, string AgentId, string Revision)
{
    public string? BuiltInFingerprint { get; init; }
    public IReadOnlyDictionary<string, string> Sources { get; init; } = new Dictionary<string, string>();
}

public enum AgentSubagentStatus
{
    Current,
    UpdateAvailable,
    NeedsReview
}

public sealed record AgentSubagentState(AgentSubagentDraft Reference, string? Title, AgentSubagentStatus Status,
    IReadOnlyList<AgentSubagentState> Subagents)
{
    /// <summary>Whether the pinned target itself is archived, missing or changed, not only one of its subagents.</summary>
    public bool Unavailable { get; init; }
}

public sealed record PrivateAgentToolDraft(string Id, bool Required, string? Source)
{
    /// <summary>Whether the owner lets this agent view the tool's images. Off unless the owner turns it on.</summary>
    public bool AllowImages { get; init; }
}

public sealed record PrivateAgentToolChoice(string Id, string Label, string Description, string Scope,
    IReadOnlyList<BuiltInSourceOption> Options, bool IsNamed, string? EmptyHint)
{
    /// <summary>The label of the tool's image opt-in, or null when the tool never returns images.</summary>
    public string? ImageOptIn { get; init; }
}

public sealed class PrivateAgentException(string message) : Exception(message)
{
    public int? SubagentIndex { get; init; }
}

/// <summary>The current owner's agent schedules.</summary>
public interface IAgentSchedules
{
    Task<AgentSchedulesPage> LoadAsync(CancellationToken ct);
    Task<AgentSchedulePreview> PreviewAsync(string cron, string timeZone, CancellationToken ct);
    Task SaveAsync(AgentScheduleDraft draft, CancellationToken ct);
    /// <summary>
    /// Enables a schedule. <paramref name="agentRevision"/> is the private agent revision the owner reviewed; it's required
    /// when that agent can view images, and a stale one is rejected.
    /// </summary>
    Task EnableAsync(Guid id, int revision, bool approved, CancellationToken ct, string? agentRevision = null);
    Task PauseAsync(Guid id, int revision, CancellationToken ct);
    Task RemoveAsync(Guid id, int revision, CancellationToken ct);
}

public sealed record AgentSchedulesPage(IReadOnlyList<AgentScheduleCard> Schedules, IReadOnlyList<ScheduleAgentChoice> Agents,
    IReadOnlyList<string> TimeZones, string? RunBlocked);

/// <summary>An agent that can be scheduled. Built-in agents list their sources; private agents use their saved sources.</summary>
public sealed record ScheduleAgentChoice(string Key, string Title, IReadOnlyList<BuiltInSourceChoice> Sources)
{
    public bool NeedsReview { get; init; }

    /// <summary>Whether the agent is allowed to view images, which its runs send to hosted inference.</summary>
    public bool ViewsImages { get; init; }

    /// <summary>The private agent's current revision, or null for a built-in version.</summary>
    public string? Revision { get; init; }
}

public sealed record AgentScheduleDraft(Guid? Id, int? Revision, string AgentKey, string Cron, string TimeZone,
    IReadOnlyDictionary<string, string> Sources);

/// <param name="Upcoming">The next local times, with offsets, the schedule runs or would run once enabled.</param>
public sealed record AgentScheduleCard(AgentScheduleDraft Draft, string AgentTitle, bool Enabled, IReadOnlyList<string> Upcoming,
    string? LastDispatch, Guid? LastRunId, string? Error)
{
    /// <summary>The current definition and sources to review before enabling the schedule.</summary>
    public IReadOnlyList<AgentApprovalNode> ApprovalNodes { get; init; } = [];
}

public sealed record AgentSchedulePreview(IReadOnlyList<string> Upcoming, string? Error);

public sealed class AgentScheduleException(string message) : Exception(message);

