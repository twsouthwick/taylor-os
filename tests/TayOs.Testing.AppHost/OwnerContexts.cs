using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Plugins;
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

    /// <summary>
    /// A user for <paramref name="owner"/> with only the owner-bound data feature <c>TayOsUsers</c> seeds, for stores a
    /// feature link creates for the user.
    /// </summary>
    public ITayOsUser User(Guid owner)
    {
        var features = new FeatureCollection();
        features.Set<IUserData>(new OwnerUserData(owner, factory));
        return new DataUser(owner, features);
    }

    public TayOsDbContext CreateDbContext(Guid owner)
    {
        var db = factory.CreateDbContext();
        db.SetOwner(owner);
        return db;
    }

    public Task<TayOsDbContext> CreateDbContextAsync(Guid owner, CancellationToken ct = default) => For(owner).CreatePlatformDbContextAsync(ct);

    public Task<OwnerLockedDbContext> CreateOwnerLockedAsync(Guid owner, CancellationToken ct) =>
        OwnerLockedDbContext.OpenAsync(CreateDbContextAsync(owner, ct), ct);

    private sealed record DataUser(Guid Id, IFeatureCollection Features) : ITayOsUser
    {
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }
}
