using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class RoutesTests
{
    [Fact]
    public async Task SignedOutVisitorIsRedirectedToSignIn()
    {
        await using var ui = new BunitContext();
        ui.AddAuthorization();
        ui.Services.AddSingleton(new OidcSignIn(null, null, null, null));
        var navigation = ui.Services.GetRequiredService<NavigationManager>();

        var routes = ui.Render<Routes>();

        routes.WaitForAssertion(() => Assert.Equal(new Uri(new Uri(navigation.BaseUri), "sign-in").AbsoluteUri, navigation.Uri));
    }

    [Fact]
    public async Task SignedInVisitorWithoutAccessIsNotRedirected()
    {
        await using var ui = new BunitContext();
        ui.AddAuthorization().SetAuthorized("visitor", AuthorizationState.Unauthorized);
        var navigation = ui.Services.GetRequiredService<NavigationManager>();

        var routes = ui.Render<Routes>();

        Assert.Equal("Access denied", routes.Find("h1").TextContent);
        Assert.Equal(navigation.BaseUri, navigation.Uri);
    }
}
