using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class OwnerIdentityTests
{
    [Theory]
    [InlineData(false, "7295cadb-6e05-4749-b57c-a12b633191b0")]
    [InlineData(true, "7295cadb-6e05-4749-b57c-a12b633191b0", "7295cadb-6e05-4749-b57c-a12b633191b0")]
    [InlineData(true, "not-an-owner-id")]
    [InlineData(true, "00000000-0000-0000-0000-000000000000")]
    [InlineData(true)]
    public async Task OwnerRequiresAnAuthenticatedUnambiguousNonEmptyClaim(bool authenticated, params string[] claims)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            claims.Select(id => new Claim(OwnerIdentity.ClaimType, id)), authenticated ? "test" : null));

        Assert.Null(OwnerIdentity.GetOwnerId(principal));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            OwnerIdentity.RequireOwnerAsync(Task.FromResult(new AuthenticationState(principal))));
    }

    [Fact]
    public async Task OwnerComesFromTheOwnerClaimNotTheDisplayIdentity()
    {
        var owner = Guid.NewGuid();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(OwnerIdentity.ClaimType, owner.ToString())],
            "test"));

        Assert.Equal(owner, OwnerIdentity.GetOwnerId(principal));
        Assert.Equal(owner, await OwnerIdentity.RequireOwnerAsync(Task.FromResult(new AuthenticationState(principal))));
    }
}
