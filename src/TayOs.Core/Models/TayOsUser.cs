using System.Security.Claims;

namespace TayOs.Models;

/// <summary>The owner of one authenticated request, circuit, or claimed job.</summary>
public sealed class TayOsUser
{
    public const string OwnerClaimType = "taylor-os-owner-id";

    private TayOsUser(Guid id) => Id = id;

    public Guid Id { get; }

    /// <summary>Reads the local owner claim from a principal supplied by the authentication boundary.</summary>
    public static TayOsUser? FromAuthenticatedPrincipal(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var claims = principal.FindAll(OwnerClaimType).Take(2).ToArray();
        return claims.Length == 1 && Guid.TryParse(claims[0].Value, out var id) && id != Guid.Empty
            ? new TayOsUser(id)
            : null;
    }

    // Used by the durable job adapter, never to turn an application-supplied owner ID into a user.
    internal static TayOsUser FromClaimedJob(Guid ownerId) => new(RequireOwnerId(ownerId));

    internal static TayOsUser ForTest(Guid ownerId) => new(RequireOwnerId(ownerId));

    private static Guid RequireOwnerId(Guid ownerId) => ownerId != Guid.Empty
        ? ownerId
        : throw new ArgumentException("A Taylor OS owner ID is required.", nameof(ownerId));
}
