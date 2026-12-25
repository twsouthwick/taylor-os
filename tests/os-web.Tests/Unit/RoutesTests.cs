using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Services;
using NSubstitute;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class RoutesTests
{
    [Theory]
    [InlineData("https://login.example.test", "auth/sign-in")]
    [InlineData(null, "sign-in")]
    public async Task SignedOutVisitorIsRedirectedToSignIn(string? authority, string destination)
    {
        await using var ui = CreateContext();
        ui.AddAuthorization();
        ui.Services.AddSingleton(new OidcSignIn(authority, authority, "test-client", "synthetic"));
        var navigation = ui.Services.GetRequiredService<NavigationManager>();

        var routes = ui.Render<Routes>();

        routes.WaitForAssertion(() => Assert.Equal(new Uri(new Uri(navigation.BaseUri), destination).AbsoluteUri, navigation.Uri));
    }

    [Fact]
    public async Task SignedOutDeepLinkIsCarriedToSignIn()
    {
        await using var ui = CreateContext();
        ui.AddAuthorization();
        ui.Services.AddSingleton(new OidcSignIn("https://login.example.test", "https://login.example.test", "test-client", "synthetic"));
        var navigation = ui.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("queue/jobs/7f3c?view=detail");

        var routes = ui.Render<Routes>();

        routes.WaitForAssertion(() => Assert.Equal(
            new Uri(new Uri(navigation.BaseUri), "auth/sign-in?ReturnUrl=%2Fqueue%2Fjobs%2F7f3c%3Fview%3Ddetail").AbsoluteUri,
            navigation.Uri));
    }

    [Fact]
    public async Task SignedInVisitorWithoutAccessIsNotRedirected()
    {
        await using var ui = CreateContext();
        ui.AddAuthorization().SetAuthorized("visitor", AuthorizationState.Unauthorized);
        var navigation = ui.Services.GetRequiredService<NavigationManager>();

        var routes = ui.Render<Routes>();

        Assert.Equal("Access denied", routes.Find("h1").TextContent);
        Assert.Equal(navigation.BaseUri, navigation.Uri);
    }

    private static BunitContext CreateContext()
    {
        var ui = new BunitContext();
        ui.Services.AddSingleton(new PaneRoutes([new TodayPaneView()]));
        // Visitors without an owner never open a user.
        ui.Services.AddSingleton(Substitute.For<TayOsUsers>());
        ui.AddBunitPersistentComponentState();
        return ui;
    }
}
