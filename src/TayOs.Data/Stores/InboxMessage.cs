namespace TayOs.Services;

internal sealed record InboxMessage(string Id, string Sender, string Subject, DateTimeOffset ReceivedAt, bool IsRead, string? Preview,
    string? ConversationId = null);

/// <summary>A read-only Inbox read. Pass <see cref="Cursor"/> null to start a full snapshot.</summary>
