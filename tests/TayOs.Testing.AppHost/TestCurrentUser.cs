using System.Security.Claims;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

public sealed class TestCurrentUser(Guid id) : ICurrentUser
{
    public TayOsUser User { get; } = TayOsUser.FromAuthenticatedPrincipal(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(TayOsUser.OwnerClaimType, id.ToString())], "Test")))
        ?? throw new ArgumentException("A non-empty test owner ID is required.", nameof(id));
}
