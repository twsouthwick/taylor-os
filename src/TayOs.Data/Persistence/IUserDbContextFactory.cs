using TayOs.Services;

namespace TayOs.Data;

public interface IUserDbContextFactory
{
    /// <summary>Opens a context for the current user. Dispose it when the operation completes.</summary>
    Task<TayOsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default);
}

internal sealed class UserDbContextFactory(ICurrentUser currentUser, OwnerDatabase database) : IUserDbContextFactory
{
    public Task<TayOsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
        database.CreateDbContextAsync(currentUser.User.Id, cancellationToken);
}

internal static class UserDbContextFactoryExtensions
{
    /// <summary>Opens a current-user context inside a transaction that holds the user's row lock until it commits or is disposed.</summary>
    internal static async Task<OwnerLockedDbContext> CreateUserLockedAsync(this IUserDbContextFactory contexts, CancellationToken ct)
    {
        var db = await contexts.CreateDbContextAsync(ct);
        try
        {
            var transaction = await db.Database.BeginTransactionAsync(ct);
            try
            {
                await db.LockUserAsync(ct);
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
}
