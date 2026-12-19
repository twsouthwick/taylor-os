using Microsoft.EntityFrameworkCore;
using TayOs.Services;

namespace TayOs.Data;

public interface IUserDbContextFactory
{
    /// <summary>Opens a context for the current user. Dispose it when the operation completes.</summary>
    Task<TayOsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default);
}

internal sealed class UserDbContextFactory(ICurrentUser currentUser, IDbContextFactory<TayOsDbContext> factory) : IUserDbContextFactory
{
    public async Task<TayOsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        var ownerId = currentUser.User.Id;
        var db = await factory.CreateDbContextAsync(cancellationToken);
        db.SetOwner(ownerId);
        return db;
    }
}

internal static class UserDbContextFactoryExtensions
{
    internal static Task<OwnerLockedDbContext> CreateOwnerLockedAsync(this IUserDbContextFactory contexts, CancellationToken ct) =>
        OwnerLockedDbContext.OpenAsync(contexts.CreateDbContextAsync(ct), ct);
}
