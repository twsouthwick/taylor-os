using System.Security.Claims;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Panes.Tests;

/// <summary>The signed-in user a circuit cascades to panes.</summary>
internal sealed class TestCurrentUser(Guid ownerId) : ICurrentUser
{
    // Through the authentication boundary, like a signed-in circuit.
    public TayOsUser User { get; } = TayOsUser.FromAuthenticatedPrincipal(new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(TayOsUser.OwnerClaimType, ownerId.ToString())], "test")))!;
}

internal static class TestCurrentUserExtensions
{
    public static BunitContext AddCurrentUser(this BunitContext context, Guid ownerId)
    {
        context.Services.AddCascadingValue<ICurrentUser>(_ => new TestCurrentUser(ownerId));
        return context;
    }
}
