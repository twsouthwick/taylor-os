using TayOs.Cards;
using TayOs.Models;

namespace TayOs.Components.Panes.AgentRuns;

public interface IAgentRunsPaneSource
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

public sealed record AgentRunDetail(AgentRunSummary Run, AgentRunResult? Result, AgentRunResult? LastSuccessful);

public sealed record AgentRunResult(string Revision, DateTimeOffset? CompletedAt, string? Text, IReadOnlyList<AgentRunSource> Sources)
{
    public IReadOnlyList<string> SourceStatuses { get; init; } = [];

    /// <summary>The validated card for a definition that opted in to card output.</summary>
    public Card? Card { get; init; }

    /// <summary>The definition opted in to card output, but the card failed validation, so only the text is shown.</summary>
    public bool CardUnavailable { get; init; }
}
