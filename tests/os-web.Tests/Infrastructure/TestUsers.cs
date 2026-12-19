using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>Binds a synthetic owner's user scope, as a request, circuit or claimed job would.</summary>
internal static class TestUsers
{
    public static ICurrentUser User(Guid owner) => CurrentUserScope.ForTest(owner);

    public static IUserDbContextFactory For(this OwnerDatabase database, Guid owner) =>
        new UserDbContextFactory(User(owner), database);

    /// <summary>Creates a scope bound to <paramref name="owner"/>; the caller disposes it.</summary>
    public static AsyncServiceScope CreateUserScope(this IServiceProvider services, Guid owner)
    {
        var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUserScope>().Bind(TayOsUser.ForTest(owner));
        return scope;
    }

    /// <summary>
    /// Binds <paramref name="owner"/> as the component's signed-in user and cascades it, as the circuit does. Call after the
    /// other registrations, since it resolves services.
    /// </summary>
    public static void BindCurrentUser(this BunitContext context, Guid owner)
    {
        context.Services.AddTaylorOsExecutionScopes();
        context.Services.AddCascadingValue(sp => sp.GetRequiredService<ICurrentUser>());
        context.Services.GetRequiredService<CurrentUserScope>().Bind(TayOsUser.ForTest(owner));
    }

    /// <summary>Resolves <typeparamref name="T"/> from a new scope bound to <paramref name="owner"/>.</summary>
    public static T For<T>(this IServiceProvider services, Guid owner) where T : notnull =>
        services.CreateUserScope(owner).ServiceProvider.GetRequiredService<T>();
}

/// <summary>A current user a test can switch, for components that follow the signed-in owner.</summary>
internal sealed class SwitchableUser(Guid owner) : ICurrentUser
{
    public Guid Owner { get; set; } = owner;

    public TayOsUser User => TayOsUser.ForTest(Owner);
}
