using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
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
        var link = layout.Find("header a[href='./settings']");

        Assert.Equal(text, link.TextContent.Trim());
        Assert.Equal(label, link.GetAttribute("aria-label"));
        Assert.Equal("./", layout.Find("header .brand").GetAttribute("href"));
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
    public void AppearanceListsDesignStylesNextToThemeAndSavesTheOwnersChoice()
    {
        using var ui = CreateDashboardContext();
        var designs = new FakeDesignStyles();
        var owner = Guid.NewGuid();
        var settings = RenderAppearance(ui, DesignUser(designs, owner));

        var select = settings.Find(".appearance-pickers .design-picker select");
        Assert.Single(settings.FindAll(".appearance-pickers theme-picker"));
        Assert.Equal("Design", settings.Find(".design-picker span").TextContent);
        Assert.Equal(["Taylor", "Material", "Fluent", "Cupertino"], select.QuerySelectorAll("option").Select(option => option.TextContent));
        Assert.Equal(["taylor", "material", "fluent", "cupertino"], select.QuerySelectorAll("option").Select(option => option.GetAttribute("value")));
        Assert.Equal("taylor", select.QuerySelector("option[selected]")?.GetAttribute("value"));

        select.Change("cupertino");

        Assert.Equal("cupertino", designs.Saved(owner));
        Assert.Equal("cupertino", settings.Find(".design-picker option[selected]").GetAttribute("value"));
        Assert.Empty(settings.FindAll("[data-control-id='design-style-error']"));
        Assert.DoesNotContain("could not be saved", settings.Markup);
    }

    [Theory]
    [InlineData("material", true, "Your design style could not be saved. The previous style is still selected.")]
    [InlineData("retired", false, "That design style isn't available.")]
    public void FailedOrRejectedDesignSaveKeepsTheSavedStyleAndSaysSo(string chosen, bool transient, string message)
    {
        using var ui = CreateDashboardContext();
        var designs = new FakeDesignStyles();
        var owner = Guid.NewGuid();
        designs.Save(owner, "taylor");
        if (transient)
            designs.FailNextSave = new TimeoutException();
        var settings = RenderAppearance(ui, DesignUser(designs, owner));

        settings.Find(".design-picker select").Change(chosen);

        Assert.Equal("taylor", designs.Saved(owner));
        Assert.Equal("taylor", settings.Find(".design-picker option[selected]").GetAttribute("value"));
        Assert.Contains(message, settings.Markup);

        // A poll deadline reloads the picker but leaves the notice until the next save attempt.
        designs.Poll(owner);
        settings.WaitForAssertion(() => Assert.Contains(message, settings.Markup));
        settings.Find(".design-picker select").Change("material");
        Assert.DoesNotContain(message, settings.Markup);
        Assert.Equal("material", designs.Saved(owner));
    }

    [Fact]
    public void DesignPickerIsDisabledWhileASaveIsPending()
    {
        using var ui = CreateDashboardContext();
        var designs = new FakeDesignStyles();
        var hold = new TaskCompletionSource();
        designs.HoldSaves = hold.Task;
        var owner = Guid.NewGuid();
        var settings = RenderAppearance(ui, DesignUser(designs, owner));

        settings.Find(".design-picker select").Change("material");
        Assert.True(settings.Find(".design-picker select").HasAttribute("disabled"));
        Assert.Null(designs.Saved(owner));

        hold.SetResult();
        settings.WaitForAssertion(() => Assert.False(settings.Find(".design-picker select").HasAttribute("disabled")));
        Assert.Equal("material", designs.Saved(owner));
        Assert.Equal("material", settings.Find(".design-picker option[selected]").GetAttribute("value"));
    }

    [Fact]
    public void DesignPickerFollowsTheOwnersChangesFromOtherSessions()
    {
        using var ui = CreateDashboardContext();
        var designs = new FakeDesignStyles();
        var owner = Guid.NewGuid();
        var settings = RenderAppearance(ui, DesignUser(designs, owner));

        designs.Save(Guid.NewGuid(), "material");
        Assert.Equal("taylor", settings.Find(".design-picker option[selected]").GetAttribute("value"));

        designs.Save(owner, "material");
        settings.WaitForAssertion(() => Assert.Equal("material", settings.Find(".design-picker option[selected]").GetAttribute("value")));
    }

    [Fact]
    public void OpenDashboardAppliesTheOwnersSavedDesignAfterItChanges()
    {
        using var ui = new BunitContext();
        ui.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var apply = ui.JSInterop.SetupVoid("taylorOs.applyDesign", _ => true);
        apply.SetVoidResult();
        var designs = new FakeDesignStyles();
        var owner = Guid.NewGuid();
        var sync = ui.Render<CascadingValue<ITayOsUser>>(parameters => parameters
            .Add(cascade => cascade.Value, DesignUser(designs, owner))
            .AddChildContent<DesignStyleSync>());

        designs.Save(Guid.NewGuid(), "material");
        Assert.Empty(apply.Invocations);

        designs.Save(owner, "material");
        sync.WaitForAssertion(() => Assert.Equal(["material"], apply.Invocations.Select(call => call.Arguments.Single())));

        // A poll deadline without a change doesn't restyle the document again.
        designs.Poll(owner);
        designs.Save(owner, "taylor");
        sync.WaitForAssertion(() => Assert.Equal(["material", "taylor"], apply.Invocations.Select(call => call.Arguments.Single())));
    }

    [Fact]
    public void DesignCatalogStartsWithTaylorAndEveryStyleIsDefinedInTheStylesheet()
    {
        var catalog = DesignStyles.Load();
        var stylesheet = File.ReadAllText(Path.Combine(PaneLayoutPage.Repository, "src", "os-web", "wwwroot", "designs.css"));

        Assert.Equal("taylor", catalog.Default.Id);
        Assert.Contains("material", catalog.Styles.Select(style => style.Id));
        Assert.All(catalog.Styles, style => Assert.Contains($":root[data-design=\"{style.Id}\"]", stylesheet));
    }

    [Fact]
    public void SettingsIndexAndSectionDetailsUseTheSameDashboardPane()
    {
        using var ui = new BunitContext();
        ui.AddDashboardShell();
        ui.Services.AddSettingsSection<SecondSection>().AddSettingsSection<FirstSection>()
            .AddSettingsSection<SecondSection>().AddPaneView<SettingsPaneView>();
        var routes = ui.Services.GetRequiredService<PaneRoutes>();
        var tabs = ui.Services.GetRequiredService<PaneViewManager>().Compose(new([], null, default, default));
        Assert.Null(routes.Match("settings/first/unknown"));
        Assert.Equal(new("settings", "first", ItemId: "edit"), routes.Match("settings/first/edit"));

        var navigation = ui.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("settings");
        var shell = ui.Render<DashboardShell>(parameters => parameters.Add(component => component.Tabs, tabs));
        Assert.Equal(["Second", "First"], shell.FindAll("nav[aria-label='Settings sections'] a").Select(link => link.TextContent.Trim()));
        Assert.Empty(shell.FindAll("[aria-label='Main content']"));

        navigation.NavigateTo("settings/first/edit");
        Assert.Equal("First", shell.Find(".settings-sections [aria-current=page]").TextContent.Trim());
        Assert.Equal("Selected detail: edit", shell.Find("[aria-label='Main content']").TextContent);

        navigation.NavigateTo("settings/second");
        Assert.Equal("Selected detail: none", shell.Find("[aria-label='Main content']").TextContent);
        Assert.Equal("Second", shell.Find(".settings-sections [aria-current=page]").TextContent.Trim());
    }

    private static BunitContext CreateDashboardContext()
    {
        var ui = new BunitContext();
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        ui.Services.AddSingleton(failures);
        ui.Services.AddSettingsSection<AppearanceSection>().AddPaneView<TodayPaneView>().AddPaneView<SettingsPaneView>();
        return ui;
    }

    private static ITayOsUser DesignUser(FakeDesignStyles designs, Guid owner)
    {
        var user = TestUsers.Features(owner);
        user.Features.Set(designs.For(owner));
        user.Features.Set(designs.Changes(owner));
        return user;
    }

    private static IRenderedComponent<CascadingValue<ITayOsUser>> RenderAppearance(BunitContext ui, ITayOsUser user) =>
        ui.Render<CascadingValue<ITayOsUser>>(parameters => parameters
            .Add(cascade => cascade.Value, user)
            .AddChildContent<AppearanceSettingsTab>(tab => tab
                .Add(pane => pane.Title, "Appearance").Add(pane => pane.Context, new([], null, default, default))));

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
