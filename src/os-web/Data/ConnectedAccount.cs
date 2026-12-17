namespace TayOs.Data;

internal sealed class ConnectedAccount
{
    public Guid OwnerId { get; init; }
    public string Provider { get; init; } = null!;
    public string ProviderAccountId { get; init; } = null!;
    public string ConnectionId { get; init; } = null!;
    public Guid Revision { get; set; }
    public byte[] ProtectedTokens { get; set; } = null!;
    /// <summary>Bumped on reconnect or credential revocation so connection-scoped cache entries become unreachable.</summary>
    public long CacheGeneration { get; set; }
    public MailboxAccount Mailbox { get; init; } = null!;
}
