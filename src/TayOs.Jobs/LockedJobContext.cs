using Microsoft.EntityFrameworkCore.Storage;

namespace TayOs.Jobs;

internal sealed class LockedJobContext(TayOsDbContextBase db, IDbContextTransaction transaction) : IAsyncDisposable
{
    public TayOsDbContextBase Db => db;

    public Guid OwnerId => db.CurrentOwnerId
        ?? throw new UnauthorizedAccessException("A Taylor OS user context is required.");

    public static async Task<LockedJobContext> OpenAsync(IUserDbContextFactory contexts, CancellationToken ct)
    {
        var db = await contexts.CreateDbContextAsync(ct);
        try
        {
            var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                await db.LockOwnerAsync(ct);
                return new(db, transaction);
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

    public Task CommitAsync(CancellationToken ct) => transaction.CommitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        await transaction.DisposeAsync();
        await db.DisposeAsync();
    }
}
