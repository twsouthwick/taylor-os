namespace TayOs.Services;

public enum CacheScopeKind
{
    None = 0,
    Public,
    Owner,
    Connection,
    Credential,
}

/// <summary>
/// Who a cache entry belongs to. <c>default</c> has no scope and is rejected. Connection and credential
/// scopes carry the durable cache generation (see <c>ConnectionCacheGeneration</c>), so bumping
/// it makes earlier entries unreachable.
/// </summary>
public readonly record struct CacheScope
{
    private CacheScope(CacheScopeKind kind, Guid ownerId, string? partitionId, long generation)
    {
        Kind = kind;
        OwnerId = ownerId;
        PartitionId = partitionId;
        Generation = generation;
    }

    public CacheScopeKind Kind { get; }
    public Guid OwnerId { get; }
    public string? PartitionId { get; }
    public long Generation { get; }

    public static CacheScope Public { get; } = new(CacheScopeKind.Public, Guid.Empty, null, 0);

    public static CacheScope Owner(Guid ownerId) => new(CacheScopeKind.Owner, RequireOwner(ownerId), null, 0);

    public static CacheScope Connection(Guid ownerId, string connectionId, long generation) =>
        new(CacheScopeKind.Connection, RequireOwner(ownerId), RequirePartition(connectionId, nameof(connectionId)), RequireGeneration(generation));

    public static CacheScope Credential(Guid ownerId, string credentialId, long generation) =>
        new(CacheScopeKind.Credential, RequireOwner(ownerId), RequirePartition(credentialId, nameof(credentialId)), RequireGeneration(generation));

    private static Guid RequireOwner(Guid ownerId) =>
        ownerId == Guid.Empty ? throw new ArgumentException("A Taylor OS owner ID is required.", nameof(ownerId)) : ownerId;

    private static long RequireGeneration(long generation) =>
        generation < 0 ? throw new ArgumentOutOfRangeException(nameof(generation)) : generation;

    // Connection and credential IDs are server-generated tokens. Anything else (including ':') is rejected
    // so it can't spoof another key segment.
    private static string RequirePartition(string id, string name) =>
        !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? id
            : throw new ArgumentException("Cache partition IDs must be 1-64 ASCII letters, digits, '-' or '_'.", name);

    public override string ToString() => $"{nameof(CacheScope)} {{ {Kind} }}";
}
