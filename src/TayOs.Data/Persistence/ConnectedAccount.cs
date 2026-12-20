using TayOs.Services;

namespace TayOs.Data;

internal sealed class ConnectedAccount : IOwnedEntity
{
    public Guid OwnerId { get; init; }
    public string Provider { get; init; } = null!;
    public string ProviderAccountId { get; init; } = null!;
    public string ConnectionId { get; init; } = null!;
    public Guid Revision { get; set; }
    public byte[] ProtectedTokens { get; set; } = null!;

    /// <summary>True only after the owner explicitly granted the extra scope that moves mail for confirmed cleanup.</summary>
    public bool CleanupEnabled { get; set; }

    /// <summary>What the latest grant for this connection allows Taylor OS to read.</summary>
    public ConnectedAccountCapabilities Capabilities { get; set; } = ConnectedAccountCapabilities.Mail;
    public string? ExcludedCalendarIds { get; set; }
    public DateTimeOffset? CalendarSyncedAt { get; set; }
    public AccountConnection Mailbox { get; init; } = null!;
}
