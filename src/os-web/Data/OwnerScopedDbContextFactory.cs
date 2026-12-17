using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

public sealed class OwnerScopedDbContextFactory
{
    private readonly IDbContextFactory<TayOsDbContext> _dbContextFactory;

    public OwnerScopedDbContextFactory(IDbContextFactory<TayOsDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public TayOsDbContext CreateDbContext(Guid ownerId)
    {
        var db = _dbContextFactory.CreateDbContext();
        db.SetOwner(ownerId);
        return db;
    }

    public async Task<TayOsDbContext> CreateDbContextAsync(Guid ownerId, CancellationToken cancellationToken = default)
    {
        var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        db.SetOwner(ownerId);
        return db;
    }
}
