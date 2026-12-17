using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;

namespace TayOs.Services;

public static class OwnerIdentity
{
    public const string ClaimType = "taylor-os-owner-id";
    public const string Policy = "TaylorOsOwner";

    public static Guid? GetOwnerId(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var claims = principal.FindAll(ClaimType).Take(2).ToArray();
        return claims.Length == 1 && Guid.TryParse(claims[0].Value, out var ownerId) && ownerId != Guid.Empty
            ? ownerId
            : null;
    }

    public static async Task<Guid> RequireOwnerAsync(Task<AuthenticationState> authenticationState) =>
        GetOwnerId((await authenticationState).User)
        ?? throw new UnauthorizedAccessException("A signed-in Taylor OS owner is required.");
}
