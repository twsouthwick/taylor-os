using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Panes.Tests;

/// <summary>
/// The signed-in user the dashboard's user boundary cascades to panes. Its change feature watches the test's registered
/// <see cref="IOwnerChanges"/>, like an opened user's owner-bound changes.
/// </summary>
internal sealed class TestCurrentUser : ITayOsUser
{
    public TestCurrentUser(Guid ownerId, IServiceProvider services)
        : this(ownerId, new Changes(topic => services.GetService<IOwnerChanges>()?.Watch(topic)))
    {
    }

    public TestCurrentUser(Guid ownerId, IOwnerChanges changes) : this(ownerId, new Changes(changes.Watch))
    {
    }

    private TestCurrentUser(Guid ownerId, IUserChanges changes)
    {
        Id = ownerId;
        Features.Set(changes);
    }

    public Guid Id { get; set; }
    public IFeatureCollection Features { get; } = new FeatureCollection();
    public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);

    private sealed class Changes(Func<ChangeTopic, IChangeToken?> watch) : IUserChanges
    {
        public IChangeToken Watch(ChangeTopic topic) => watch(topic) ?? new CancellationChangeToken(CancellationToken.None);
    }
}

/// <summary>The owner a scoped service that hasn't moved onto the handed user still reads from DI.</summary>
internal sealed class TestScopeOwner(Guid ownerId) : ICurrentUser
{
    public TayOsUser User { get; } = TayOsUser.FromAuthenticatedPrincipal(new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(TayOsUser.OwnerClaimType, ownerId.ToString())], "test")))!;
}

internal static class TestCurrentUserExtensions
{
    public static BunitContext AddCurrentUser(this BunitContext context, Guid ownerId)
    {
        context.Services.AddCascadingValue<ITayOsUser>(services => new TestCurrentUser(ownerId, services));
        return context;
    }

    /// <summary>Cascades the user whose changes the context's registered <see cref="FakeOwnerChanges"/> watches.</summary>
    public static BunitContext AddCurrentUser(this BunitContext context)
    {
        context.Services.AddCascadingValue<ITayOsUser>(services =>
            new TestCurrentUser(((FakeOwnerChanges)services.GetRequiredService<IOwnerChanges>()).Owner, services));
        return context;
    }
}
