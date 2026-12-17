namespace TayOs.Data;

internal sealed class ConnectedAccount
{
    public Guid OwnerId { get; init; }
    public string Provider { get; init; } = null!;
    public string ProviderAccountId { get; init; } = null!;
    public string ConnectionId { get; init; } = null!;
    public Guid Revision { get; set; }
    public byte[] ProtectedTokens { get; set; } = null!;
    public string? CalendarSnapshot { get; set; }
    public string? ExcludedCalendarIds { get; set; }
    public DateTimeOffset? CalendarSyncedAt { get; set; }
    public MailboxAccount Mailbox { get; init; } = null!;
}
