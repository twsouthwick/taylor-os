using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Data;

internal static class ExecutionScopes
{
    internal static void AddTaylorOsExecutionScopes(this IServiceCollection services)
    {
        services.TryAddScoped<CurrentUserScope>();
        services.TryAddScoped<ICurrentUser>(sp => sp.GetRequiredService<CurrentUserScope>());
        services.TryAddSingleton<IOwnerScopeFactory, OwnerScopeFactory>();
        services.TryAddSingleton<TayOsUsers, ScopedTayOsUsers>();
    }

    private sealed class OwnerScopeFactory(IServiceScopeFactory scopes, TayOsUsers users) : IOwnerScopeFactory
    {
        public ValueTask<AsyncServiceScope> CreateSystemScopeAsync() => scopes.CreateSystemScopeAsync();

        public ValueTask<AsyncServiceScope> CreateOwnerScopeAsync(Guid ownerId, CancellationToken ct) =>
            scopes.CreateUserScopeAsync(TayOsUser.FromDatabaseOwner(ownerId), ct);

        public ValueTask<IOpenTayOsUser> OpenUserAsync(Guid ownerId, CancellationToken ct) =>
            users.OpenAsync(TayOsUser.FromDatabaseOwner(ownerId), ct);
    }

    /// <summary>
    /// Opens a scope bound to no owner, for owner-agnostic system services that take owner IDs explicitly. Resolving the
    /// current user in it throws.
    /// </summary>
    internal static IServiceScope CreateSystemScope(this IServiceScopeFactory scopes) => scopes.CreateScope();

    /// <inheritdoc cref="CreateSystemScope"/>
    internal static ValueTask<AsyncServiceScope> CreateSystemScopeAsync(this IServiceScopeFactory scopes) =>
        ValueTask.FromResult(scopes.CreateAsyncScope());

    /// <summary>
    /// Creates a scope for one user, for work that starts outside a request or circuit, and builds the user's features
    /// before returning it. It opens the user through <see cref="TayOsUsers"/>; disposing the scope disposes the user.
    /// </summary>
    internal static async ValueTask<AsyncServiceScope> CreateUserScopeAsync(this IServiceScopeFactory scopes, TayOsUser user,
        CancellationToken ct = default) =>
        new(await ScopedTayOsUsers.OpenScopeAsync(scopes, user, requireUser: false, ct));
}
