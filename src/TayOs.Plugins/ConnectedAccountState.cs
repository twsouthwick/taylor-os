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
    public string[] AccessIds { get; init; } = [];
    public ConnectedAccountAccess Access => new(AccessIds);

    /// <summary>Tests access membership in a database query over projected account state.</summary>
    public static bool HasAccess(string[] ids, string id) => ids.Contains(id, StringComparer.Ordinal);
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
            AccessIds = account.AccessIds
        }));
}

/// <summary>Provider-owned, credential-free grants. An alias limits the read to one account.</summary>
public interface ILocalAccountSource
{
    Task<IReadOnlyList<AccountGrant>> ReadAsync(ITayOsUser user, string? alias, CancellationToken ct);
}

/// <summary>The opened user's stored account grants for revision-fenced work.</summary>
public interface IUserAccountGrants
{
    /// <summary>
    /// The revision of the grant for <paramref name="alias"/>, or null when the account is missing, doesn't bind as that
    /// alias or doesn't bind <typeparamref name="TFeature"/>.
    /// </summary>
    Task<Guid?> ReadRevisionAsync<TFeature>(string alias, CancellationToken ct) where TFeature : class;

    /// <summary>Binds the stored grant only if it matches the revision the caller is fencing its work on.</summary>
    Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindAsync(string alias, Guid revision,
        CancellationToken ct);
}

public static class UserAccountGrantExtensions
{
    extension(ITayOsUser user)
    {
        public Task<Guid?> ReadAccountRevisionAsync<TFeature>(string alias, CancellationToken ct) where TFeature : class =>
            user.Features.Get<IUserAccountGrants>() is { } grants
                ? grants.ReadRevisionAsync<TFeature>(alias, ct)
                : Task.FromResult<Guid?>(null);

        public Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindAccountAsync(
            string alias, Guid revision, CancellationToken ct) =>
            user.Features.Get<IUserAccountGrants>() is { } grants
                ? grants.BindAsync(alias, revision, ct)
                : Task.FromResult<(IConnectedAccount?, AccountGrantBindingStatus)>((null, AccountGrantBindingStatus.GrantMissing));
    }
}

public enum AccountGrantBindingStatus
{
    GrantMissing,
    RevisionChanged,
    ProviderUnavailable,
    Bound,
    ReconnectRequired
}
