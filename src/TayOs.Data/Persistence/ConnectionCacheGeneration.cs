namespace TayOs.Data;

/// <summary>
/// The shared-cache generation for one owner's connection. It is kept apart from the connection so a
/// disconnect can bump it durably; reconnect and credential revocation bump it too, making earlier
/// connection-scoped cache entries unreachable. Rows are removed only with their owner.
/// </summary>
internal sealed class ConnectionCacheGeneration : IOwnedEntity
{
    public Guid OwnerId { get; init; }
    public string ConnectionId { get; init; } = null!;
    public long Generation { get; set; }
}
