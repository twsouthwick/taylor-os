using TayOs.Accounts;

namespace TayOs.Data;

/// <summary>The owner-scoped state a module can fence its work on, without access to delegated credentials.</summary>
public sealed class ConnectedAccountState
{
    public Guid OwnerId { get; init; }
    public required string Alias { get; init; }
    public required string DisplayName { get; init; }

    /// <summary>The account provider's ID, such as "graph" or "google".</summary>
    public string Provider { get; init; } = "";
    public Guid Revision { get; init; }
    public long CacheGeneration { get; init; }
    public ConnectedAccountCapabilities Capabilities { get; init; }
}

public interface IConnectedAccountState
{
    /// <summary>Reads connection state on the supplied owner context, joining its transaction when present.</summary>
    IQueryable<ConnectedAccountState> Query(TayOsDbContextBase db);

    /// <summary>Makes earlier cache entries unreachable. The caller must hold the owner lock.</summary>
    Task InvalidateCacheAsync(TayOsDbContextBase db, string alias, CancellationToken ct);
}
