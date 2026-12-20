namespace TayOs.Data;

internal enum CopilotSessionStatus
{
    Running,
    Completed,
    Failed,
    Cancelled
}

/// <summary>The only event types a Copilot session journal stores. Each has a fixed payload shape.</summary>
internal enum CopilotSessionEventType
{
    UserMessage,
    AssistantMessage,
    ToolCall,
    ToolResult,
    ToolFailed,
    RunFailed,
    ContentOmitted
}

/// <summary>One Copilot session a job attempt ran, owned by the job's owner.</summary>
internal sealed class CopilotSession : IOwnedEntity
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid JobId { get; set; }
    public int Attempt { get; set; }
    public string Agent { get; set; } = null!;
    public string? Model { get; set; }
    public CopilotSessionStatus Status { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset? EndedAtUtc { get; set; }
}

/// <summary>
/// One append-only session event. <see cref="Payload"/> is redacted, then protected per owner and session; it is never
/// logged.
/// </summary>
internal sealed class CopilotSessionEvent : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public Guid SessionId { get; set; }
    public long Sequence { get; set; }
    public CopilotSessionEventType Type { get; set; }
    public DateTimeOffset TimestampUtc { get; set; }
    public string Payload { get; set; } = null!;
}
