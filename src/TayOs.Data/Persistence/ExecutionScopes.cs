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
    }

    private sealed class OwnerScopeFactory(IServiceScopeFactory scopes) : IOwnerScopeFactory
    {
        public ValueTask<AsyncServiceScope> CreateSystemScopeAsync() => scopes.CreateSystemScopeAsync();

        public ValueTask<AsyncServiceScope> CreateOwnerScopeAsync(Guid ownerId) =>
            scopes.CreateUserScopeAsync(TayOsUser.FromDatabaseOwner(ownerId));
    }

    internal static IServiceScope CreateSystemScope(this IServiceScopeFactory scopes)
    {
        var scope = scopes.CreateScope();
        try
        {
            scope.ServiceProvider.GetRequiredService<CurrentUserScope>().MarkSystem();
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    internal static async ValueTask<AsyncServiceScope> CreateSystemScopeAsync(this IServiceScopeFactory scopes)
    {
        var scope = scopes.CreateAsyncScope();
        try
        {
            scope.ServiceProvider.GetRequiredService<CurrentUserScope>().MarkSystem();
            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    /// <summary>Creates a scope for one user, for work that starts outside a request, circuit or job scope.</summary>
    internal static IServiceScope CreateUserScope(this IServiceScopeFactory scopes, TayOsUser user)
    {
        var scope = scopes.CreateScope();
        try
        {
            scope.ServiceProvider.GetRequiredService<CurrentUserScope>().Bind(user);
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    internal static async ValueTask<AsyncServiceScope> CreateUserScopeAsync(this IServiceScopeFactory scopes, TayOsUser user)
    {
        var scope = scopes.CreateAsyncScope();
        try
        {
            scope.ServiceProvider.GetRequiredService<CurrentUserScope>().Bind(user);
            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }
}
