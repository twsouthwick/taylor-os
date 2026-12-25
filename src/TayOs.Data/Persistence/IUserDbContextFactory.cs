using Microsoft.EntityFrameworkCore;
using TayOs.Services;

namespace TayOs.Data;

internal sealed class UserDbContextFactory(ICurrentUser currentUser, IDbContextFactory<TayOsDbContext> factory) : IUserDbContextFactory
{
    public async Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        var ownerId = currentUser.User.Id;
        var db = await factory.CreateDbContextAsync(cancellationToken);
        db.SetOwner(ownerId);
        return db;
    }
}

/// <summary>Opens contexts for one opened user's owner, regardless of the scope that reads it.</summary>
internal sealed class OwnerUserData(Guid ownerId, IDbContextFactory<TayOsDbContext> factory) : IUserData
{
    public async Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken cancellationToken = default)
    {
        var db = await factory.CreateDbContextAsync(cancellationToken);
        db.SetOwner(ownerId);
        return db;
    }
}

internal static class UserDbContextFactoryExtensions
{
    /// <summary>
    /// Opens the current user's context with the platform sets. It's the same user-scoped context
    /// <see cref="IUserDbContextFactory.CreateDbContextAsync"/> returns, typed for platform stores.
    /// </summary>
    internal static async Task<TayOsDbContext> CreatePlatformDbContextAsync(this IUserDbContextFactory contexts,
        CancellationToken ct = default) =>
        (TayOsDbContext)await contexts.CreateDbContextAsync(ct);

    internal static Task<OwnerLockedDbContext> CreateOwnerLockedAsync(this IUserDbContextFactory contexts, CancellationToken ct) =>
        OwnerLockedDbContext.OpenAsync(contexts.CreatePlatformDbContextAsync(ct), ct);
}
