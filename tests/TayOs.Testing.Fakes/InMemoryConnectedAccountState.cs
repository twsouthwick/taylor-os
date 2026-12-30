using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Testing.Fakes;

/// <summary>Isolated account state for EF async queries without relational translation or transactions.</summary>
public sealed class InMemoryConnectedAccountState : IConnectedAccountState, IAsyncDisposable
{
    private readonly Store _store = new(new DbContextOptionsBuilder<Store>()
        .UseInMemoryDatabase($"account-state-{Guid.NewGuid():N}")
        .Options);

    public void Set(ConnectedAccountState account)
    {
        if (_store.Accounts.Find(account.OwnerId, account.Alias) is { } existing)
            _store.Entry(existing).CurrentValues.SetValues(account);
        else
            _store.Accounts.Add(account);
        _store.SaveChanges();
    }

    public bool Remove(Guid owner, string alias)
    {
        if (_store.Accounts.Find(owner, alias) is not { } account)
            return false;
        _store.Accounts.Remove(account);
        _store.SaveChanges();
        return true;
    }

    public IQueryable<ConnectedAccountState> Query(TayOsDbContextBase db)
    {
        var accounts = _store.Accounts.AsNoTracking();
        return db.CurrentOwnerId is { } owner ? accounts.Where(account => account.OwnerId == owner) : accounts;
    }

    public async Task InvalidateCacheAsync(TayOsDbContextBase db, string alias, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var owner = db.CurrentOwnerId ?? throw new InvalidOperationException("An owner-scoped context is required.");
        if (await _store.Accounts.FindAsync([owner, alias], ct) is { } account)
        {
            _store.Entry(account).Property(state => state.CacheGeneration).CurrentValue++;
            await _store.SaveChangesAsync(ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _store.Database.EnsureDeletedAsync();
        }
        finally
        {
            await _store.DisposeAsync();
        }
    }

    private sealed class Store(DbContextOptions<Store> options) : DbContext(options)
    {
        public DbSet<ConnectedAccountState> Accounts => Set<ConnectedAccountState>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<ConnectedAccountState>().HasKey(account => new { account.OwnerId, account.Alias });
    }
}
