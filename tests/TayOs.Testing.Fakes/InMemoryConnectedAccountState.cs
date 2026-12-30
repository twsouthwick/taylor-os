using TayOs.Data;

namespace TayOs.Testing.Fakes;

/// <summary>In-memory state for synchronous LINQ reads, not a substitute for EF query translation or transactions.</summary>
public sealed class InMemoryConnectedAccountState : IConnectedAccountState
{
    private readonly Dictionary<(Guid Owner, string Alias), ConnectedAccountState> _accounts = [];

    public void Set(ConnectedAccountState account) => _accounts[(account.OwnerId, account.Alias)] = account;

    public bool Remove(Guid owner, string alias) => _accounts.Remove((owner, alias));

    public IQueryable<ConnectedAccountState> Query(TayOsDbContextBase db) =>
        _accounts.Values.Where(account => db.CurrentOwnerId is null || account.OwnerId == db.CurrentOwnerId)
            .ToArray().AsQueryable();

    public Task InvalidateCacheAsync(TayOsDbContextBase db, string alias, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var owner = db.CurrentOwnerId ?? throw new InvalidOperationException("An owner-scoped context is required.");
        if (_accounts.TryGetValue((owner, alias), out var account))
            Set(new()
            {
                OwnerId = account.OwnerId,
                Alias = account.Alias,
                DisplayName = account.DisplayName,
                Provider = account.Provider,
                Revision = account.Revision,
                Access = account.Access,
                CacheGeneration = account.CacheGeneration + 1
            });
        return Task.CompletedTask;
    }
}
