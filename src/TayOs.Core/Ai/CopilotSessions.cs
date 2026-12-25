using System.Text.Json.Nodes;
using TayOs.Services;

namespace TayOs.Ai;

public enum CopilotSessionStatus
{
    Running,
    Completed,
    Failed,
    Cancelled
}

/// <summary>The only event types a Copilot session journal stores. Each has a fixed payload shape.</summary>
public enum CopilotSessionEventType
{
    UserMessage,
    AssistantMessage,
    ToolCall,
    ToolResult,
    ToolFailed,
    RunFailed,
    ContentOmitted
}

public sealed record CopilotSessionView(Guid Id, Guid JobId, int Attempt, string Agent, string? Model,
    CopilotSessionStatus Status, DateTimeOffset StartedAtUtc, DateTimeOffset? EndedAtUtc);

/// <param name="Payload">The redacted payload, or null when it can no longer be decrypted.</param>
public sealed record CopilotSessionEventView(long Sequence, CopilotSessionEventType Type, DateTimeOffset TimestampUtc,
    JsonObject? Payload);

/// <summary>Reads one user's Copilot session journals (#263), for the dashboard and the JSONL export.</summary>
public interface ICopilotSessionReader
{
    /// <summary>The most sessions or events one read returns.</summary>
    const int MaxPage = 500;

    /// <summary>The owner's running sessions, then the most recently started, up to <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<CopilotSessionView>> ListAsync(int limit, CancellationToken ct);

    Task<CopilotSessionView?> GetAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Reads the session's events in sequence order, after <paramref name="afterSequence"/>.</summary>
    Task<IReadOnlyList<CopilotSessionEventView>> ReadEventsAsync(Guid sessionId, long afterSequence, int limit,
        CancellationToken ct);
}

public static class CopilotSessionUserExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>The user's Copilot session journals, added by the AI module's owner link.</summary>
        public ICopilotSessionReader CopilotSessions => user.Features.Get<ICopilotSessionReader>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with Copilot sessions.");
    }
}
