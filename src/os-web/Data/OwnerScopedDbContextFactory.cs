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

    internal static async Task LockOwnerAsync(TayOsDbContext db, Guid ownerId, CancellationToken ct)
    {
        if (db.CurrentOwnerId != ownerId || db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An owner-scoped transaction is required.");
        }

        var owners = await db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM owners WHERE "Id" = {ownerId} FOR UPDATE""")
            .ToListAsync(ct);
        if (owners.Count == 0)
        {
            throw new InvalidOperationException("The owner no longer exists.");
        }
    }
}
