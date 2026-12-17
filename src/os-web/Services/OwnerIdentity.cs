using System.Security.Claims;

namespace TayOs.Services;

public static class OwnerIdentity
{
    public const string ClaimType = "taylor-os-owner-id";

    // The owner claim must be added by server-side identity mapping after authentication,
    // never copied directly from a client-controlled request or external token claim.
    public static Guid? GetOwnerId(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var claim = principal.FindFirst(ClaimType)?.Value;
        if (claim is null)
        {
            return null;
        }

        if (!Guid.TryParse(claim, out var ownerId) || ownerId == Guid.Empty)
        {
            throw new InvalidOperationException($"The authenticated principal has an invalid '{ClaimType}' claim.");
        }

        return ownerId;
    }
}
