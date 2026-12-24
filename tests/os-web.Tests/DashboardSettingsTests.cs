using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Components.Layout;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Appearance;
using TayOs.Components.Panes.Today;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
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
        var link = layout.Find("header a[href='./settings/appearance']");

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

        Assert.Empty(ui.Render<MainLayout>().FindAll("header .masthead-settings"));
    }

    [Fact]
    public void AppearanceHasThemeAndSignOutInTheSharedShell()
    {
        using var ui = CreateDashboardContext();
        var settings = ui.Render<AppearanceSettingsTab>(parameters => parameters
            .Add(tab => tab.Title, "Appearance").Add(tab => tab.Context, new([], null, default, default)));

        Assert.Single(settings.FindAll("theme-picker"));
        Assert.Equal("Sign out", settings.Find("form[method='post'][action='auth/sign-out'] button[type='submit']").TextContent);
    }

    [Fact]
    public void SettingsRendersFakeSectionsInRegistrationOrderAndBindsDetails()
    {
        using var ui = new BunitContext();
        ui.AddDashboardShell();
        ui.Services.AddSettingsSection<SecondSection>().AddSettingsSection<FirstSection>()
            .AddSettingsSection<SecondSection>().AddPaneView<SettingsPaneView>();
        var routes = ui.Services.GetRequiredService<PaneRoutes>();
        var tabs = ui.Services.GetRequiredService<PaneViewManager>().Compose(new([], null, default, default));
        Assert.Equal("./settings/second", routes.LandingHref("settings"));
        Assert.Null(routes.Match("settings/first/unknown"));
        Assert.Equal(new("settings", "first", ItemId: "edit"), routes.Match("settings/first/edit"));

        var navigation = ui.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("settings/first/edit");
        var shell = ui.Render<DashboardShell>(parameters => parameters.Add(component => component.Tabs, tabs));
        Assert.Equal(["Second", "First"], shell.FindAll("nav[aria-label='Settings sections'] a").Select(link => link.TextContent.Trim()));
        Assert.Equal("First", shell.Find("[aria-current=page]").TextContent.Trim());
        Assert.Equal("Selected detail: edit", shell.Find("[aria-label='Main content']").TextContent);

        navigation.NavigateTo("settings/second");
        Assert.Equal("Selected detail: none", shell.Find("[aria-label='Main content']").TextContent);
        Assert.Equal("Second", shell.Find("[aria-current=page]").TextContent.Trim());
    }

    private static BunitContext CreateDashboardContext()
    {
        var ui = new BunitContext();
        ui.Services.AddSettingsSection<AppearanceSection>().AddPaneView<TodayPaneView>().AddPaneView<SettingsPaneView>();
        return ui;
    }

    private sealed class FirstSection : SettingsSectionView<FixtureSettingsTab>
    {
        public override string Id => "first";
        public override string Title => "First";
        public override string Icon => "";
        public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
        public override IReadOnlyList<PaneDetailRoute> DetailRoutes => [PaneDetailRoute.ForSection("edit")];
    }

    private sealed class SecondSection : SettingsSectionView<FixtureSettingsTab>
    {
        public override string Id => "second";
        public override string Title => "Second";
        public override string Icon => "";
        public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
    }

    private sealed class FixtureSettingsTab : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls() =>
            [new PaneTextControl("detail", PaneRegion.Main, $"Selected detail: {Navigation?.Current.ItemId ?? "none"}")];
    }
}
