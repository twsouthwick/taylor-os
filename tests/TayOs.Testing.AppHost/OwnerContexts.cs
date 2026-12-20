using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// Opens contexts for a chosen synthetic owner, so tests can arrange and inspect several users' rows.
/// Application code opens contexts for the current user through <see cref="IUserDbContextFactory"/>.
/// </summary>
internal sealed class OwnerContexts(IDbContextFactory<TayOsDbContext> factory)
{
    public IDbContextFactory<TayOsDbContext> Factory => factory;

    /// <summary>The current-user factory a scope bound to <paramref name="owner"/> would resolve.</summary>
    public IUserDbContextFactory For(Guid owner) => new UserDbContextFactory(CurrentUserScope.ForTest(owner), factory);

    public TayOsDbContext CreateDbContext(Guid owner)
    {
        var db = factory.CreateDbContext();
        db.SetOwner(owner);
        return db;
    }

    public Task<TayOsDbContext> CreateDbContextAsync(Guid owner, CancellationToken ct = default) => For(owner).CreatePlatformDbContextAsync(ct);

    public Task<OwnerLockedDbContext> CreateOwnerLockedAsync(Guid owner, CancellationToken ct) =>
        OwnerLockedDbContext.OpenAsync(CreateDbContextAsync(owner, ct), ct);
}
