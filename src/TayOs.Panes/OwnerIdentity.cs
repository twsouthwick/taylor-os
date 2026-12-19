using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using TayOs.Models;

namespace TayOs.Services;

public static class OwnerIdentity
{
    public const string ClaimType = TayOsUser.OwnerClaimType;
    public const string Policy = "TaylorOsOwner";

    public static TayOsUser? GetTayOsUser(ClaimsPrincipal principal) => TayOsUser.FromAuthenticatedPrincipal(principal);

    public static Guid? GetOwnerId(ClaimsPrincipal principal) => GetTayOsUser(principal)?.Id;

    public static async Task<Guid> RequireOwnerAsync(Task<AuthenticationState> authenticationState) =>
        GetOwnerId((await authenticationState).User)
        ?? throw new UnauthorizedAccessException("A signed-in Taylor OS owner is required.");
}
