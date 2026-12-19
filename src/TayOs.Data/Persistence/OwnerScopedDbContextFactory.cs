using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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

    /// <summary>
    /// Opens an owner-scoped context in a new transaction whose first statement locks the owner's row, so the caller's
    /// reads and writes serialize with every other owner-locked change. Disposing without
    /// <see cref="OwnerLockedDbContext.CommitAsync"/> rolls back and releases the lock. Throws
    /// <see cref="OwnerMissingException"/>, after releasing the context, when the owner no longer exists. Locks the
    /// caller takes afterwards, such as a job lease, stay explicit at the call site.
    /// </summary>
    internal async Task<OwnerLockedDbContext> CreateOwnerLockedAsync(Guid ownerId, CancellationToken ct)
    {
        var db = await CreateDbContextAsync(ownerId, ct);
        try
        {
            var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                await LockOwnerAsync(db, ownerId, ct);
                return new OwnerLockedDbContext(db, transaction);
            }
            catch
            {
                await transaction.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    internal static async Task LockOwnerAsync(TayOsDbContext db, Guid ownerId, CancellationToken ct)
    {
        if ((await OwnerLockQuery(db, ownerId).ToListAsync(ct)).Count == 0)
        {
            throw new OwnerMissingException();
        }
    }

    internal static void LockOwner(TayOsDbContext db, Guid ownerId)
    {
        if (OwnerLockQuery(db, ownerId).ToList().Count == 0)
        {
            throw new OwnerMissingException();
        }
    }

    // Serializes an owner's job enqueues, connection changes, and prepared-operation previews.
    private static IQueryable<Guid> OwnerLockQuery(TayOsDbContext db, Guid ownerId)
    {
        if (db.CurrentOwnerId != ownerId || db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("An owner-scoped transaction is required.");
        }

        return db.Database.SqlQuery<Guid>($"""SELECT "Id" AS "Value" FROM owners WHERE "Id" = {ownerId} FOR UPDATE""");
    }
}

/// <summary>An owner-scoped context inside a transaction that holds the owner's row lock until it commits or is disposed.</summary>
internal sealed class OwnerLockedDbContext(TayOsDbContext db, IDbContextTransaction transaction) : IAsyncDisposable
{
    public TayOsDbContext Db => db;

    public Task CommitAsync(CancellationToken ct) => transaction.CommitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync();
        await db.DisposeAsync();
    }
}

internal sealed class OwnerMissingException() : InvalidOperationException("The owner no longer exists.");
