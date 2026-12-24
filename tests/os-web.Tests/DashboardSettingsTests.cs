using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Layout;
using TayOs.Components.Pages;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class DashboardSettingsTests
{
    [Theory]
    [InlineData("sample@example.test", "sample@example.test", "sample@example.test, Settings")]
    [InlineData(null, "Settings", "Settings")]
    public void OwnerCanOpenSettingsFromTheMasthead(string? name, string text, string label)
    {
        using var ui = CreateDashboardContext();
        ui.AddAuthorization().SetAuthorized("owner").SetPolicies(OwnerIdentity.Policy);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            name is null ? [] : [new Claim(ClaimTypes.Name, name)], "test"));

        var layout = ui.Render<CascadingValue<Task<AuthenticationState>>>(parameters => parameters
            .Add(cascade => cascade.Value, Task.FromResult(new AuthenticationState(principal)))
            .AddChildContent<MainLayout>());
        var link = layout.Find("header a[href='settings']");

        Assert.Equal(text, link.TextContent.Trim());
        Assert.Equal(label, link.GetAttribute("aria-label"));
        Assert.Equal("./today", layout.Find("header .brand").GetAttribute("href"));
        Assert.Empty(layout.FindAll("header form, header theme-picker"));
    }

    [Fact]
    public void SignedOutMastheadDoesNotAdvertiseSettings()
    {
        using var ui = CreateDashboardContext();
        ui.AddAuthorization();

        Assert.Empty(ui.Render<MainLayout>().FindAll("header a[href='settings']"));
    }

    [Fact]
    public void PersonalSettingsHasThemeSignOutAndAWayBack()
    {
        using var ui = CreateDashboardContext();
        var settings = ui.Render<Settings>();

        Assert.Equal("./today", settings.Find("main a").GetAttribute("href"));
        Assert.Single(settings.FindAll("main theme-picker"));
        Assert.Equal("Sign out", settings.Find("form[method='post'][action='auth/sign-out'] button[type='submit']").TextContent);
    }

    private static BunitContext CreateDashboardContext()
    {
        var ui = new BunitContext();
        ui.Services.AddSingleton(new PaneRoutes([new TodayPaneView()]));
        return ui;
    }
}
