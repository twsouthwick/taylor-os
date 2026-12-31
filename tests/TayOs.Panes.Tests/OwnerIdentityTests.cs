using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class OwnerIdentityTests
{
    public static TheoryData<bool, string[]> InvalidOwnerClaims => new()
    {
        { false, ["7295cadb-6e05-4749-b57c-a12b633191b0"] },
        { true, ["7295cadb-6e05-4749-b57c-a12b633191b0", "7295cadb-6e05-4749-b57c-a12b633191b0"] },
        { true, ["not-an-owner-id"] },
        { true, ["00000000-0000-0000-0000-000000000000"] },
        { true, [] },
    };

    [Theory]
    [MemberData(nameof(InvalidOwnerClaims))]
    public void OwnerRequiresAnAuthenticatedUnambiguousNonEmptyClaim(bool authenticated, string[] claims)
    {
        // Arrange
        var principal = Principal(authenticated, claims.Select(id => new Claim(OwnerIdentity.ClaimType, id)));

        // Act
        var owner = OwnerIdentity.GetOwnerId(principal);

        // Assert
        Assert.Null(owner);
    }

    [Theory]
    [MemberData(nameof(InvalidOwnerClaims))]
    public async Task RequiringAnOwnerWithoutAnAuthenticatedUnambiguousNonEmptyClaimIsUnauthorized(bool authenticated, string[] claims)
    {
        // Arrange
        var principal = Principal(authenticated, claims.Select(id => new Claim(OwnerIdentity.ClaimType, id)));

        // Act
        var required = await Record.ExceptionAsync(() =>
            OwnerIdentity.RequireOwnerAsync(Task.FromResult(new AuthenticationState(principal))));

        // Assert
        Assert.IsType<UnauthorizedAccessException>(required);
    }

    [Fact]
    public void OwnerComesFromTheOwnerClaimNotTheDisplayIdentity()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var principal = OwnerWithDisplayIdentity(owner);

        // Act
        var found = OwnerIdentity.GetOwnerId(principal);

        // Assert
        Assert.Equal(owner, found);
    }

    [Fact]
    public async Task RequiredOwnerComesFromTheOwnerClaimNotTheDisplayIdentity()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var principal = OwnerWithDisplayIdentity(owner);

        // Act
        var required = await OwnerIdentity.RequireOwnerAsync(Task.FromResult(new AuthenticationState(principal)));

        // Assert
        Assert.Equal(owner, required);
    }

    private static ClaimsPrincipal OwnerWithDisplayIdentity(Guid owner) => Principal(true,
        [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(OwnerIdentity.ClaimType, owner.ToString())]);

    private static ClaimsPrincipal Principal(bool authenticated, IEnumerable<Claim> claims) =>
        new(new ClaimsIdentity(claims, authenticated ? "test" : null));
}
