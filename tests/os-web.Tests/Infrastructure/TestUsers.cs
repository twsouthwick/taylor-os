using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using TayOs.Data;
using TayOs.Jobs;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>Binds a synthetic owner's user scope, as a request, circuit or claimed job would.</summary>
internal static class TestUsers
{
    public static ICurrentUser User(Guid owner) => CurrentUserScope.ForTest(owner);

    public static TayOsUser Identity(Guid owner) =>
        TayOsUser.FromAuthenticatedPrincipal(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(TayOsUser.OwnerClaimType, owner.ToString())], "test")))
        ?? throw new ArgumentException("A Taylor OS owner ID is required.", nameof(owner));

    public static WorkerJobExecution Execution(JobSnapshot job, IJobLeaseStore leases, ILogger? logger = null) =>
        new(job, Identity(job.OwnerId), leases, logger);

    public static void AddTestUserFeatures(this IServiceCollection services, Guid owner, IUserAccounts? accounts = null)
    {
        var user = Substitute.For<ITayOsUser>();
        var features = new FeatureCollection();
        features.Set(accounts ?? Substitute.For<IUserAccounts>());
        user.Id.Returns(owner);
        user.Features.Returns(features);
        user.ChangeToken.Returns(new CancellationChangeToken(CancellationToken.None));
        services.AddSingleton(user);
    }

    /// <summary>Creates a scope bound to <paramref name="owner"/>; the caller disposes it.</summary>
    public static AsyncServiceScope CreateUserScope(this IServiceProvider services, Guid owner)
    {
        var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUserScope>().Bind(Identity(owner));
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
        context.Services.GetRequiredService<CurrentUserScope>().Bind(Identity(owner));
    }

    /// <summary>Resolves <typeparamref name="T"/> from a new scope bound to <paramref name="owner"/>.</summary>
    public static T For<T>(this IServiceProvider services, Guid owner) where T : notnull =>
        services.CreateUserScope(owner).ServiceProvider.GetRequiredService<T>();
}

/// <summary>A current user a test can switch, for components that follow the signed-in owner.</summary>
internal sealed class SwitchableUser(Guid owner) : ICurrentUser
{
    public Guid Owner { get; set; } = owner;

    public TayOsUser User => TestUsers.Identity(Owner);
}
