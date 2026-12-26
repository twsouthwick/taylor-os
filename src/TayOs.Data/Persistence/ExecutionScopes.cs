using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Data;

internal static class ExecutionScopes
{
    internal static void AddTaylorOsExecutionScopes(this IServiceCollection services)
    {
        services.TryAddSingleton<IOwnerScopeFactory, OwnerScopeFactory>();
        services.TryAddSingleton<TayOsUsers, ScopedTayOsUsers>();
    }

    private sealed class OwnerScopeFactory(IServiceScopeFactory scopes, TayOsUsers users) : IOwnerScopeFactory
    {
        public ValueTask<AsyncServiceScope> CreateSystemScopeAsync() => scopes.CreateSystemScopeAsync();

        public ValueTask<IOpenTayOsUser> OpenUserAsync(Guid ownerId, CancellationToken ct) =>
            users.OpenAsync(TayOsUser.FromDatabaseOwner(ownerId), ct);
    }

    /// <summary>
    /// Opens a scope for owner-agnostic system services that take owner IDs explicitly.
    /// </summary>
    internal static IServiceScope CreateSystemScope(this IServiceScopeFactory scopes) => scopes.CreateScope();

    /// <inheritdoc cref="CreateSystemScope"/>
    internal static ValueTask<AsyncServiceScope> CreateSystemScopeAsync(this IServiceScopeFactory scopes) =>
        ValueTask.FromResult(scopes.CreateAsyncScope());

}
