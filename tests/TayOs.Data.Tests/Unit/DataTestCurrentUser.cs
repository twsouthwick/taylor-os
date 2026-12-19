using System.Security.Claims;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Tests;

internal sealed class DataTestCurrentUser(Guid owner) : ICurrentUser
{
    public TayOsUser User { get; } = TayOsUser.FromAuthenticatedPrincipal(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(TayOsUser.OwnerClaimType, owner.ToString())], "Test")))!;
}
