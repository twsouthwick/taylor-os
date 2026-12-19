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
    internal static Task<OwnerLockedDbContext> CreateOwnerLockedAsync(this IUserDbContextFactory contexts, CancellationToken ct) =>
        OwnerLockedDbContext.OpenAsync(contexts.CreateDbContextAsync(ct), ct);
}
