using Microsoft.EntityFrameworkCore;
using TayOs.Accounts;
using TayOs.Services;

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
    public ConnectedAccountAccess Access { get; init; }
}

public interface IConnectedAccountState
{
    /// <summary>Reads connection state on the supplied owner context, joining its transaction when present.</summary>
    IQueryable<ConnectedAccountState> Query(TayOsDbContextBase db);

    /// <summary>Makes earlier cache entries unreachable. The caller must hold the owner lock.</summary>
    Task InvalidateCacheAsync(TayOsDbContextBase db, string alias, CancellationToken ct);
}

public sealed record ProviderAccountStateQuery(Func<TayOsDbContextBase, IQueryable<ConnectedAccountState>> Query)
{
    /// <summary>Limits the projection of provider-managed accounts to current opt-ins in the caller's transaction.</summary>
    public string? RequiredProviderOptIn { get; init; }

    internal static ProviderAccountStateQuery For<TRow>(string provider) where TRow : ProviderAccountRow =>
        new(db => db.Set<TRow>().Select(account => new ConnectedAccountState
        {
            OwnerId = account.OwnerId,
            Alias = account.Alias,
            DisplayName = account.Connection.DisplayName!,
            Provider = provider,
            Revision = account.Revision,
            CacheGeneration = db.Set<ConnectionCacheGeneration>()
                .Where(row => row.OwnerId == account.OwnerId && row.ConnectionId == account.Alias)
                .Select(row => (long?)row.Generation).SingleOrDefault() ?? 0,
            Access = account.Access
        }));
}

/// <summary>Provider-owned, credential-free grants. An alias limits the read to one account.</summary>
public interface ILocalAccountSource
{
    Task<IReadOnlyList<AccountGrant>> ReadAsync(ITayOsUser user, string? alias, CancellationToken ct);
}

/// <summary>Reads the current owner's delegated grant revisions, so a module can fence its reads on them.</summary>
public interface IConnectedAccountRevisions
{
    /// <summary>
    /// The revision of the grant for <paramref name="alias"/>, or null when the account is missing, doesn't bind as that
    /// alias or doesn't bind <typeparamref name="TFeature"/>.
    /// </summary>
    Task<Guid?> ReadAsync<TFeature>(ITayOsUser user, string alias, CancellationToken ct) where TFeature : class;

    /// <summary>Binds the stored grant only if it matches the revision the caller is fencing its work on.</summary>
    Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindAsync(ITayOsUser user, string alias, Guid revision,
        CancellationToken ct);
}

public enum AccountGrantBindingStatus
{
    GrantMissing,
    RevisionChanged,
    ProviderUnavailable,
    Bound
}
