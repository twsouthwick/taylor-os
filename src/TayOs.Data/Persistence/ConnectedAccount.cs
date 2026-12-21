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

    public ConnectedAccountAccess Access { get; set; }
    public AccountConnection Mailbox { get; init; } = null!;
}
