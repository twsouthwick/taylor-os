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
using TayOs.Components.Panes.Settings;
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
        // Arrange
        using var ui = CreateDashboardContext();
        ui.AddAuthorization().SetAuthorized("owner").SetPolicies(OwnerIdentity.Policy);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            name is null ? [] : [new Claim(ClaimTypes.Name, name)], "test"));

        // Act
        var layout = ui.Render<CascadingValue<Task<AuthenticationState>>>(parameters => parameters
            .Add(cascade => cascade.Value, Task.FromResult(new AuthenticationState(principal)))
            .AddChildContent<MainLayout>());
        // Assert
        var link = layout.Find("header a[href='./settings']");
        Assert.Equal(text, link.TextContent.Trim());
        Assert.Equal(label, link.GetAttribute("aria-label"));
        Assert.Equal("./", layout.Find("header .brand").GetAttribute("href"));
        Assert.Empty(layout.FindAll("header form, header .theme-picker"));
    }

    [Fact]
    public void SignedOutMastheadDoesNotAdvertiseSettings()
    {
        // Arrange
        using var ui = CreateDashboardContext();
        ui.AddAuthorization();

        // Act
        var layout = ui.Render<MainLayout>();

        // Assert
        Assert.Empty(layout.FindAll("header .masthead-settings"));
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef01234567", true)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789ABCDEF0123456789ABCDEF", true)]
    [InlineData("0123456789abcdef0123456789abcdef0123456z", false)]
    [InlineData("0123456", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void SettingsShowsTheSignedInAccountAndOnlyValidShortRevisionsInAbout(string? revision, bool visible)
    {
        // Arrange
        using var ui = CreateDashboardContext();
        ui.AddAuthorization().SetAuthorized("owner@example.test");
        ui.Renderer.SetRendererInfo(new RendererInfo("Static", isInteractive: false));

        // Act
        var settings = ui.Render(new SettingsPaneView(new(revision)).Content(new([], null, default, default)));

        // Assert
        Assert.Equal("Account", settings.Find("#settings-account").TextContent);
        Assert.Contains("owner@example.test", settings.Markup);
        Assert.Equal("Appearance", settings.Find("[aria-label='Appearance'] h2").TextContent);
        Assert.Equal("Sign out", settings.Find("form[method='post'][action='auth/sign-out'] button[type='submit']").TextContent);
        Assert.Empty(settings.FindAll("a[href*='connections'], a[href*='pages'], footer"));
        Assert.Empty(settings.FindAll("[aria-labelledby='settings-account'] code"));
        Assert.Equal(visible ? ["About"] : [], settings.FindAll("#settings-about").Select(heading => heading.TextContent));
        Assert.Equal(visible ? [revision![..12]] : [], settings.FindAll(".settings-revision code").Select(code => code.TextContent));
    }

    [Fact]
    public void AppearanceListsDesignStylesNextToTheme()
    {
        // Arrange
        using var ui = CreateDashboardContext();
        var designs = new FakeDesignStyles();
        var owner = Guid.NewGuid();

        // Act
        var settings = RenderAppearance(ui, DesignUser(designs, owner));

        // Assert
        var select = settings.Find(".appearance-pickers .design-picker select");
        Assert.Single(settings.FindAll(".appearance-pickers .theme-picker select"));
        Assert.Equal("Design", settings.Find(".design-picker span").TextContent);
        Assert.Equal(["Fluent", "Material", "Cupertino"], select.QuerySelectorAll("option").Select(option => option.TextContent));
        Assert.Equal(["fluent", "material", "cupertino"], select.QuerySelectorAll("option").Select(option => option.GetAttribute("value")));
        Assert.Equal("fluent", select.QuerySelector("option[selected]")?.GetAttribute("value"));
    }

    [Fact]
    public void AppearanceSavesTheOwnersDesignStyleChoice()
    {
        // Arrange
        using var ui = CreateDashboardContext();
        var designs = new FakeDesignStyles();
        var owner = Guid.NewGuid();
        var settings = RenderAppearance(ui, DesignUser(designs, owner));

        // Act
        settings.Find(".design-picker select").Change("cupertino");

        // Assert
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
        // Arrange
        using var ui = CreateDashboardContext();
        var designs = new FakeDesignStyles();
        var owner = Guid.NewGuid();
        designs.Save(owner, "fluent");
        if (transient)
            designs.FailNextSave = new TimeoutException();
        var settings = RenderAppearance(ui, DesignUser(designs, owner));

        // Act
        settings.Find(".design-picker select").Change(chosen);
        var savedAfterFailure = designs.Saved(owner);
        var selectedAfterFailure = settings.Find(".design-picker option[selected]").GetAttribute("value");
        var markupAfterFailure = settings.Markup;

        designs.Poll(owner);
        settings.WaitForState(() => settings.Markup.Contains(message, StringComparison.Ordinal));
        var markupAfterPoll = settings.Markup;
        settings.Find(".design-picker select").Change("material");

        // Assert
        Assert.Equal("fluent", savedAfterFailure);
        Assert.Equal("fluent", selectedAfterFailure);
        Assert.Contains(message, markupAfterFailure);
        Assert.Contains(message, markupAfterPoll);
        Assert.DoesNotContain(message, settings.Markup);
        Assert.Equal("material", designs.Saved(owner));
    }

    [Fact]
    public void DesignPickerIsDisabledWhileASaveIsPending()
    {
        // Arrange
        using var ui = CreateDashboardContext();
        var designs = new FakeDesignStyles();
        var hold = new TaskCompletionSource();
        designs.HoldSaves = hold.Task;
        var owner = Guid.NewGuid();
        var settings = RenderAppearance(ui, DesignUser(designs, owner));

        // Act
        settings.Find(".design-picker select").Change("material");
        var wasDisabled = settings.Find(".design-picker select").HasAttribute("disabled");
        var savedWhilePending = designs.Saved(owner);

        hold.SetResult();

        // Assert
        Assert.True(wasDisabled);
        Assert.Null(savedWhilePending);
        settings.WaitForAssertion(() => Assert.False(settings.Find(".design-picker select").HasAttribute("disabled")));
        Assert.Equal("material", designs.Saved(owner));
        Assert.Equal("material", settings.Find(".design-picker option[selected]").GetAttribute("value"));
    }

    [Fact]
    public void DesignPickerFollowsTheOwnersChangesFromOtherSessions()
    {
        // Arrange
        using var ui = CreateDashboardContext();
        var designs = new FakeDesignStyles();
        var owner = Guid.NewGuid();
        var settings = RenderAppearance(ui, DesignUser(designs, owner));

        // Act
        designs.Save(Guid.NewGuid(), "material");
        var selectedAfterOtherOwnerChanged = settings.Find(".design-picker option[selected]").GetAttribute("value");
        designs.Save(owner, "material");

        // Assert
        Assert.Equal("fluent", selectedAfterOtherOwnerChanged);
        settings.WaitForAssertion(() => Assert.Equal("material", settings.Find(".design-picker option[selected]").GetAttribute("value")));
    }

    [Fact]
    public void OpenDashboardAppliesTheOwnersSavedDesignAfterItChanges()
    {
        // Arrange
        using var ui = new BunitContext();
        ui.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var apply = ui.JSInterop.SetupVoid("taylorOs.applyAppearance", _ => true);
        apply.SetVoidResult();
        var designs = new FakeDesignStyles();
        var owner = Guid.NewGuid();
        var sync = ui.Render<CascadingValue<ITayOsUser>>(parameters => parameters
            .Add(cascade => cascade.Value, DesignUser(designs, owner))
            .AddChildContent<AppearanceSync>());

        // Act
        designs.Save(Guid.NewGuid(), "material");
        var invocationsAfterOtherOwnerChanged = apply.Invocations.ToArray();
        designs.Save(owner, "material");
        sync.WaitForState(() => apply.Invocations.Count > 0);
        var stylesAfterOwnerChanged = apply.Invocations.Select(call => call.Arguments[0]).ToArray();

        // A poll deadline without a change doesn't restyle the document again.
        designs.Poll(owner);
        designs.Save(owner, "cupertino");

        // Assert
        Assert.Empty(invocationsAfterOtherOwnerChanged);
        Assert.Equal<object?>(["material"], stylesAfterOwnerChanged);
        sync.WaitForAssertion(() => Assert.Equal(["material", "cupertino"], apply.Invocations.Select(call => call.Arguments[0])));
    }

    [Fact]
    public void DesignCatalogStartsWithFluentAndEveryOtherStyleIsDefinedInTheStylesheet()
    {
        // Arrange
        var stylesheet = File.ReadAllText(Path.Combine(PaneLayoutPage.Repository, "src", "os-web", "wwwroot", "designs.css"));

        // Act
        var catalog = DesignStyles.Load();

        // Assert
        Assert.Equal(["fluent", "material", "cupertino"], catalog.Styles.Select(style => style.Id));
        Assert.Equal("fluent", catalog.Default.Id);
        Assert.Equal("fluent", catalog.Resolve("taylor").Id);
        Assert.All(catalog.Styles.Skip(1), style => Assert.Contains($":root[data-design=\"{style.Id}\"]", stylesheet));
        Assert.DoesNotContain("data-design=\"taylor\"", stylesheet);
    }

    [Theory]
    [InlineData("connections", "./connections")]
    [InlineData("connections/accounts/work?accounts=connected", "./connections")]
    [InlineData("pages", "./pages")]
    [InlineData("settings", "./settings")]
    [InlineData("manage", "./connections")]
    [InlineData("settings/connections/accounts/work?accounts=connected", "./connections")]
    [InlineData("settings/pages", "./pages")]
    public void ConnectionsPagesAndSettingsLinksSelectTheirOwnNavigationEntry(string path, string entry)
    {
        // Arrange
        using var ui = new BunitContext();
        ui.AddDashboardShell();
        ui.Services.AddPaneView<TayOs.Components.Panes.Settings.ConnectionsPaneView>().AddPaneView<PagesPaneView>()
            .AddPaneView<SettingsPaneView>();
        var tabs = ui.Services.GetRequiredService<PaneViewManager>().Compose(new([], null, default, default));

        ui.Services.GetRequiredService<NavigationManager>().NavigateTo(path);

        // Act
        var shell = ui.Render<DashboardShell>(parameters => parameters.Add(component => component.Tabs, tabs)
            .Add(component => component.ShowActivePane, false));

        // Assert
        Assert.Equal(["./connections", "./pages", "./settings"],
            shell.FindAll("#pane-list a").Select(link => link.GetAttribute("href")));
        Assert.Equal(entry, Assert.Single(shell.FindAll("#pane-list a[aria-current=true]")).GetAttribute("href"));
    }

    private static BunitContext CreateDashboardContext()
    {
        var ui = new BunitContext();
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        ui.Services.AddSingleton(failures);
        ui.Services.AddPaneView<TodayPaneView>().AddPaneView<SettingsPaneView>();
        return ui;
    }

    private static ITayOsUser DesignUser(FakeDesignStyles designs, Guid owner)
    {
        var user = TestUsers.Features(owner);
        user.Features.Set(designs.For(owner));
        user.Features.Set(designs.DisplayFor(owner));
        user.Features.Set(designs.Changes(owner));
        return user;
    }

    private static IRenderedComponent<CascadingValue<ITayOsUser>> RenderAppearance(BunitContext ui, ITayOsUser user) =>
        ui.Render<CascadingValue<ITayOsUser>>(parameters => parameters
            .Add(cascade => cascade.Value, user)
            .AddChildContent<AppearanceSettingsTab>(tab => tab
                .Add(pane => pane.Title, "Appearance").Add(pane => pane.Context, new([], null, default, default))));

}
