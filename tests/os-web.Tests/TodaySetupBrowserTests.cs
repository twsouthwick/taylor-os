using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Playwright;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Agents;
using TayOs.Components.Panes.Appearance;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Onboarding;
using TayOs.Components.Panes.Ski;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Traffic;
using TayOs.Components.Panes.Weather;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Models;
using TayOs.Mountains;
using TayOs.Pages;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using TayOs.Today;
using Xunit;
using static Microsoft.Playwright.Assertions;
using static TayOs.Weather.WeatherPlaceUserExtensions;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class TodaySetupBrowserTests(ChromiumFixture chromium, TodaySetupBrowserTests.Host host)
    : IClassFixture<ChromiumFixture>, IClassFixture<TodaySetupBrowserTests.Host>
{
    private static readonly AccountProvider Provider = new("Fixture Mail", "/unused/connect",
        [new(TestAccountProviders.MailRead, ["mail.read"])], ["openid"]);
    private static readonly PaneAccount Account = new("fixture", "Fixture account", Provider.Label, "/unused/change", "/unused/remove",
        MailAccountAccess.Read, Provider);
    private static readonly PaneInboxMailbox Mailbox = new("fixture", "Fixture mailbox", "Fixture Mail", DateTimeOffset.UtcNow, null, false, false);
    private static readonly SavedWeatherPlace Place = new(new(1, "Portland", "Oregon", "United States", 45.52, -122.68), null, true);
    private static readonly SavedSkiResort Resort = new(1, "Fixture Mountain", 46, -121, null, null);
    private static readonly NewsSubscriptionView Feed = new(Guid.NewGuid(), "https://news.example.test/feed", "Fixture feed", null, null,
        false, null, null, 1);

    public static TheoryData<int, string> Designs => new()
    {
        { 390, "material" }, { 1280, "material" }, { 390, "fluent" }, { 1280, "fluent" }, { 390, "cupertino" }, { 1280, "cupertino" },
    };

    /// <summary>Each style at a desktop width, plus the phone width for one style.</summary>
    public static TheoryData<int, string> Behaviors => new()
    {
        { 1280, "material" }, { 1280, "fluent" }, { 1280, "cupertino" }, { 390, "material" },
    };

    /// <summary>Each style at a desktop width, plus the narrowest service layout for one style.</summary>
    public static TheoryData<int, string> ServiceBehaviors => new()
    {
        { 1280, "material" }, { 1280, "fluent" }, { 1280, "cupertino" }, { 360, "fluent" },
    };

    public static TheoryData<int, string> ServiceDesigns
    {
        get
        {
            var data = new TheoryData<int, string> { { 360, "fluent" } };
            foreach (var row in Designs)
                data.Add((int)row[0], (string)row[1]);
            return data;
        }
    }

    public static TheoryData<int, string, string> BehaviorsAndSources => Cross(Behaviors, "weather", "mail", "all");

    public static TheoryData<int, string, string> DesignsAndSkiPaths => Cross(Designs, "/", "/p/today", "/today");

    public static TheoryData<int, string, string, string> BehaviorsAndRoutes
    {
        get
        {
            var data = new TheoryData<int, string, string, string>();
            foreach (var row in Behaviors)
            {
                foreach (var (path, title) in new[] { ("/weather", "Weather"), ("/news", "News"), ("/connections", "Connections"),
                    ("/settings/connections", "Connections"), ("/manage", "Connections"), ("/pages", "Pages"), ("/settings/pages", "Pages") })
                    data.Add((int)row[0], (string)row[1], path, title);
            }
            return data;
        }
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task ASavedAccountOffersItsRemoveAction(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(SavedSources(style), width, path: null);
        var page = context.Pages.Single();

        // Act
        await OpenConnectionAsync(page, "accounts/fixture");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Remove account Fixture account" })).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task AFollowedOpmlListOffersUnfollow(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(SavedSources(style), width, path: null);
        var page = context.Pages.Single();

        // Act
        await OpenConnectionAsync(page, "news");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Unfollow list" })).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task APausedFeedFromAListNamesItsListAndOffersResume(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(SavedSources(style), width, path: null);
        var page = context.Pages.Single();

        // Act
        await OpenConnectionAsync(page, $"news/{Feed.Id:D}");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(page.GetByText("Added by the OPML list", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Resume feed" })).ToBeEnabledAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task ASavedWeatherPlaceOffersItsRemoveAction(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(SavedSources(style), width, path: null);
        var page = context.Pages.Single();

        // Act
        await OpenConnectionAsync(page, "weather/1");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Remove place: Portland", Exact = false })).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task ASavedTrafficCameraOffersItsRemoveAction(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(SavedSources(style), width, path: null);
        var page = context.Pages.Single();

        // Act
        await OpenConnectionAsync(page, "traffic-cameras/1");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Remove Fixture camera" })).ToBeEnabledAsync();
    }

    private static readonly IntegrationProvider[] Providers =
    [
        new("fixture", "Fixture Mail"),
        new("fixture-feeds", "Fixture feeds")
        {
            Capabilities = [typeof(IFeedEntriesFeature)],
            SetupCapabilities = [typeof(IFeedEntriesFeature)]
        },
        new("fixture-places", "Fixture places")
        {
            Capabilities = [typeof(TayOs.Weather.IWeatherPlaceSearch)],
            SetupCapabilities = [typeof(TayOs.Weather.IWeatherPlaceSearch)]
        }
    ];

    [BrowserTheory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public async Task ADisabledAssistantNeedsAttentionOnlyAfterOptInAndWithAnActiveDependency(bool previouslyEnabled,
        bool dailyEditionEnabled, bool needsAttention)
    {
        // Arrange
        var fixture = new Fixture
        {
            ShowProviderSettings = true,
            AssistantPreviouslyEnabled = previouslyEnabled,
            DailyEditionEnabled = dailyEditionEnabled,
        };
        await using var context = await OpenAsync(fixture, 1280, path: null);
        var page = context.Pages.Single();

        // Act
        await GoToAsync(page, "/connections");

        // Assert
        var assistance = page.GetByRole(AriaRole.Region, new() { Name = "AI and assistance", Exact = true });
        await Expect(assistance.GetByRole(AriaRole.Link, new() { Name = "Fixture assistant Off" })).ToBeVisibleAsync();
        var attention = page.Locator(".connections-attention");
        if (needsAttention)
            await Expect(AssistantAttention(page)).ToContainTextAsync("Your daily Today Paper edition needs this service.");
        else
            await Expect(attention).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [InlineData(1280)]
    public async Task TheAssistantsAttentionLinkOpensItsSettings(int width)
    {
        // Arrange
        await using var context = await OpenAsync(AssistantNeedingAttention(), width, "/connections");
        var page = context.Pages.Single();

        // Act
        await AssistantAttention(page).PressAsync("Enter");

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections/assistance/~s~fixture-assistant"));
    }

    [BrowserTheory]
    [InlineData(1280)]
    public async Task TurningOnTheAssistantClearsItsAttention(int width)
    {
        // Arrange
        await using var context = await OpenAsync(AssistantNeedingAttention(), width, "/connections");
        var page = context.Pages.Single();
        await AssistantAttention(page).PressAsync("Enter");
        var toggle = page.GetByRole(AriaRole.Switch, new() { Name = "Fixture assistant" });

        // Act
        await toggle.PressAsync("Space");

        // Assert
        await Expect(toggle).ToHaveAttributeAsync("aria-checked", "true");
        await Expect(page.Locator(".connections-attention")).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [MemberData(nameof(ServiceDesigns))]
    public async Task ConnectionsListsTappableServicesWithoutProvidersOrAttention(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { ShowProviderSettings = true, Designs = DesignsFor(style) }, width, path: null);
        var page = context.Pages.Single();

        // Act
        await GoToAsync(page, "/connections");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "Providers", IncludeHidden = true })).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Needs attention", Exact = true })).ToHaveCountAsync(0);
        var bounds = (await AssistantService(page).BoundingBoxAsync())!;
        Assert.True(bounds.Width >= 44 && bounds.Height >= 44);
    }

    [BrowserTheory]
    [MemberData(nameof(ServiceDesigns))]
    public async Task OpeningAServiceFromTheKeyboardShowsItBesideTheListOrInASheet(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { ShowProviderSettings = true, Designs = DesignsFor(style) }, width, "/connections");
        var page = context.Pages.Single();

        // Act
        await AssistantService(page).PressAsync("Enter");

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections/assistance/~s~fixture-assistant"));
        await Expect(page.Locator(".pane-layout__detail").GetByRole(AriaRole.Switch, new() { Name = "Fixture assistant" })).ToBeVisibleAsync();
        if (width > 896)
        {
            await Expect(page.Locator(".pane-layout__detail:popover-open")).ToHaveCountAsync(0);
            var list = (await page.Locator(".connections").BoundingBoxAsync())!;
            var detail = (await page.Locator(".pane-layout__detail").BoundingBoxAsync())!;
            Assert.True(detail.X >= list.X + list.Width);
        }
        else
            await Expect(page.GetByRole(AriaRole.Dialog, new() { Name = "Fixture assistant" })).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(ServiceDesigns))]
    public async Task TurningOnAServiceConfirmsItIsSetUp(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { ShowProviderSettings = true, Designs = DesignsFor(style) }, width, "/connections");
        var page = context.Pages.Single();
        await AssistantService(page).PressAsync("Enter");
        var detailPane = page.Locator(".pane-layout__detail");
        var toggle = detailPane.GetByRole(AriaRole.Switch, new() { Name = "Fixture assistant" });

        // Act
        await toggle.PressAsync("Space");

        // Assert
        await Expect(toggle).ToHaveAttributeAsync("aria-checked", "true");
        await Expect(detailPane.GetByRole(AriaRole.Status)).ToContainTextAsync("Fixture assistant is set up.");
        await AssertNoGapsAsync(page, width);
    }

    [BrowserTheory]
    [MemberData(nameof(ServiceBehaviors))]
    public async Task ClosingAServiceReturnsToConnections(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { ShowProviderSettings = true, Designs = DesignsFor(style) }, width, "/connections");
        var page = context.Pages.Single();
        await AssistantService(page).PressAsync("Enter");
        await page.Locator(".pane-layout__detail").GetByRole(AriaRole.Switch, new() { Name = "Fixture assistant" }).WaitForAsync();

        // Act
        if (width <= 896)
            await page.Keyboard.PressAsync("Escape");
        else
            await CloseConnectionAsync(page, width);

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections"));
    }

    [BrowserTheory]
    [MemberData(nameof(ServiceBehaviors))]
    public async Task TheSamplesServiceListsItsFeaturesButNotItself(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { ShowProviderSettings = true, Designs = DesignsFor(style) }, width, "/connections");
        var page = context.Pages.Single();
        var samples = page.GetByRole(AriaRole.Region, new() { Name = "Development samples", Exact = true });

        // Act
        await samples.GetByRole(AriaRole.Link, new() { Name = "Fixture samples", Exact = false }).PressAsync("Enter");

        // Assert
        var detailPane = page.Locator(".pane-layout__detail");
        await Expect(detailPane.GetByRole(AriaRole.Switch)).ToHaveCountAsync(5);
        await Expect(detailPane.GetByRole(AriaRole.Switch, new() { Name = "Fixture samples" })).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task WithoutSourcesTheRootLandsInGetStartedWithoutToday(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, path: null, isolated: true);
        var page = context.Pages.Single();

        // Act
        await GoToAsync(page, "/");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(GetStarted(page)).ToBeVisibleAsync();
        await Expect(page.Locator("#pane-list [aria-current=true]")).ToHaveTextAsync("Get started");
        await Expect(page.Locator("#pane-list a[href='./p/today'], .page-layout")).ToHaveCountAsync(0);
        await AssertNoGapsAsync(page, width);
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task GetStartedSetupLinksFollowTheKeyboardOrderWithAVisibleFocus(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/", isolated: true);
        var page = context.Pages.Single();
        var addPlace = page.GetByRole(AriaRole.Link, new() { Name = "Add a weather place", Exact = true });
        var followFeed = page.GetByRole(AriaRole.Link, new() { Name = "Follow a feed", Exact = true });
        await page.GetByRole(AriaRole.Link, new() { Name = "Add account", Exact = true }).FocusAsync();

        // Act
        await page.Keyboard.PressAsync("Tab");
        var placeFocused = await IsFocusedAsync(addPlace);
        var outline = await addPlace.EvaluateAsync<string>("link => getComputedStyle(link).outlineStyle");
        await page.Keyboard.PressAsync("Tab");

        // Assert
        Assert.True(placeFocused);
        Assert.Equal("solid", outline);
        await Expect(followFeed).ToBeFocusedAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task TheFirstSavedSourceLeavesGetStartedForToday(int width, string style)
    {
        // Arrange
        var fixture = new Fixture { Designs = DesignsFor(style) };
        await using var context = await OpenAsync(fixture, width, "/", isolated: true);
        var page = context.Pages.Single();

        // Act
        fixture.ChangePlaces([Place]);

        // Assert
        await Expect(page.Locator("#pane-list [aria-current=true]")).ToHaveTextAsync("Today");
        await Expect(page.Locator("#pane-list a[href='./get-started']")).ToHaveCountAsync(0);
        await Expect(page.Locator(".onboarding-progress")).ToHaveCountAsync(0);
        await Expect(page).ToHaveURLAsync(Url("/"));
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task RemovingTheLastSourceBringsGetStartedBack(int width, string style)
    {
        // Arrange
        var fixture = new Fixture { Designs = DesignsFor(style) };
        await using var context = await OpenAsync(fixture, width, "/", isolated: true);
        var page = context.Pages.Single();
        var getStarted = page.Locator("#pane-list a[href='./get-started']");
        fixture.ChangePlaces([Place]);
        await getStarted.WaitForAsync(new() { State = WaitForSelectorState.Detached });

        // Act
        fixture.ChangePlaces([]);

        // Assert
        await Expect(getStarted).ToHaveCountAsync(1);
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task AHiddenReadersRouteExplainsItselfWithOnlyASetupLink(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, path: null, isolated: true);
        var page = context.Pages.Single();

        // Act
        await GoToAsync(page, "/weather");

        // Assert
        var unavailable = page.Locator("section.pane-unavailable");
        await Expect(unavailable.GetByRole(AriaRole.Heading, new() { Name = "Weather isn't available yet" })).ToBeVisibleAsync();
        await Expect(unavailable.GetByRole(AriaRole.Link)).ToHaveCountAsync(1);
        await AssertNoGapsAsync(page, width);
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task AHiddenReadersSetupLinkOpensItsConnectionsSetup(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/weather", isolated: true);
        var page = context.Pages.Single();

        // Act
        await page.Locator("section.pane-unavailable").GetByRole(AriaRole.Link, new() { Name = "Set up Weather in Connections" })
            .PressAsync("Enter");

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections/weather/add"));
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task GoingBackFromSetupReturnsToTheHiddenReadersExplanation(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/weather", isolated: true);
        var page = context.Pages.Single();
        var unavailable = page.Locator("section.pane-unavailable");
        await unavailable.GetByRole(AriaRole.Link, new() { Name = "Set up Weather in Connections" }).PressAsync("Enter");
        await page.WaitForURLAsync(Url("/connections/weather/add"));

        // Act
        await page.GoBackAsync();

        // Assert
        await Expect(unavailable.GetByRole(AriaRole.Heading, new() { Name = "Weather isn't available yet" })).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task AddAWeatherPlaceOpensItsSetup(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/", isolated: true);
        var page = context.Pages.Single();

        // Act
        await page.GetByRole(AriaRole.Link, new() { Name = "Add a weather place", Exact = true }).PressAsync("Enter");

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections/weather/add"));
        await Expect(page.GetByLabel("City or postal code", new() { Exact = true })).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task ClosingWeatherSetupReturnsToConnections(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/", isolated: true);
        var page = context.Pages.Single();
        await page.GetByRole(AriaRole.Link, new() { Name = "Add a weather place", Exact = true }).PressAsync("Enter");
        await page.GetByLabel("City or postal code", new() { Exact = true }).WaitForAsync();

        // Act
        await CloseConnectionAsync(page, width);

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections"));
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task ConnectionsIsTheCurrentDestinationWithoutManageOrAppearance(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, path: null, isolated: true);
        var page = context.Pages.Single();

        // Act
        await GoToAsync(page, "/connections");

        // Assert
        var navigation = Navigation(page);
        await Expect(navigation.GetByRole(AriaRole.Link, new() { Name = "Manage", Exact = true, IncludeHidden = true })).ToHaveCountAsync(0);
        await Expect(navigation.GetByRole(AriaRole.Link, new() { Name = "Appearance", IncludeHidden = true })).ToHaveCountAsync(0);
        await Expect(NavigationLink(page, "Connections")).ToHaveAttributeAsync("aria-current", "true");
        Assert.True(await page.EvaluateAsync<int>("document.documentElement.scrollWidth") <= width);
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task TabbingFromConnectionsInTheNavigationOpensPages(int width, string style)
    {
        // Arrange
        var phone = width <= 896;
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/connections", isolated: true);
        var page = context.Pages.Single();
        var connections = NavigationLink(page, "Connections");
        var pages = NavigationLink(page, "Pages");
        await OpenNavigationAsync(page, phone);
        var connectionsBox = await connections.BoundingBoxAsync();
        await connections.FocusAsync();

        // Act
        await page.Keyboard.PressAsync("Tab");
        var pagesFocused = await IsFocusedAsync(pages);
        await page.Keyboard.PressAsync("Enter");

        // Assert
        Assert.True(pagesFocused);
        if (phone)
            Assert.True(connectionsBox?.Height >= 44);
        await Expect(page).ToHaveURLAsync(Url("/pages"));
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "New page", Exact = true })).ToBeVisibleAsync();
        await Expect(pages).ToHaveAttributeAsync("aria-current", "true");
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task ConnectionsInTheNavigationReturnsFromPagesWithTheKeyboard(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/pages", isolated: true);
        var page = context.Pages.Single();
        var connections = NavigationLink(page, "Connections");
        await OpenNavigationAsync(page, width <= 896);
        await connections.FocusAsync();

        // Act
        await page.Keyboard.PressAsync("Enter");

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections"));
        await Expect(connections).ToHaveAttributeAsync("aria-current", "true");
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task FollowingANewsFeedOpensItsSetupInASheetOrBesideTheList(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/connections", isolated: true);
        var page = context.Pages.Single();

        // Act
        await FollowANewsFeed(page).PressAsync("Enter");

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections/news/add"));
        await Expect(page.GetByLabel("Feed URL", new() { Exact = true })).ToBeVisibleAsync();
        if (width <= 896)
            await Expect(page.Locator(".pane-layout__detail:popover-open .pane-layout__sheet-title")).ToBeFocusedAsync();
        Assert.True(await page.EvaluateAsync<int>("document.documentElement.scrollWidth") <= width);
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task BrowserBackFromFeedSetupClosesItAndShowsConnections(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/connections", isolated: true);
        var page = context.Pages.Single();
        await FollowANewsFeed(page).PressAsync("Enter");
        await page.GetByLabel("Feed URL", new() { Exact = true }).WaitForAsync();

        // Act
        await page.GoBackAsync();

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections"));
        await Expect(page.Locator(".pane-layout__detail:popover-open")).ToHaveCountAsync(0);
        await Expect(FollowANewsFeed(page)).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task BrowserForwardReopensFeedSetup(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/connections", isolated: true);
        var page = context.Pages.Single();
        await FollowANewsFeed(page).PressAsync("Enter");
        await page.GetByLabel("Feed URL", new() { Exact = true }).WaitForAsync();
        await page.GoBackAsync();
        await page.WaitForURLAsync(Url("/connections"));

        // Act
        await page.GoForwardAsync();

        // Assert
        await Expect(page.GetByLabel("Feed URL", new() { Exact = true })).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task TheFirstSourceAddsTodayAndItsReaderWithoutLeavingConnections(int width, string style)
    {
        // Arrange
        var fixture = new Fixture { Designs = DesignsFor(style) };
        await using var context = await OpenAsync(fixture, width, "/connections", isolated: true);
        var page = context.Pages.Single();

        // Act
        fixture.ChangePlaces([Place]);

        // Assert
        await Expect(page.Locator("#pane-list a[href='./weather']")).ToHaveCountAsync(1);
        await Expect(page.Locator("#pane-list a[href='./p/today']")).ToHaveCountAsync(1);
        await Expect(page).ToHaveURLAsync(Url("/connections"));
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task RemovingTheLastSourceRemovesTodayAndItsReader(int width, string style)
    {
        // Arrange
        var fixture = new Fixture { Designs = DesignsFor(style) };
        await using var context = await OpenAsync(fixture, width, "/connections", isolated: true);
        var page = context.Pages.Single();
        var weatherPane = page.Locator("#pane-list a[href='./weather']");
        fixture.ChangePlaces([Place]);
        await weatherPane.WaitForAsync(new() { State = WaitForSelectorState.Attached });

        // Act
        fixture.ChangePlaces([]);

        // Assert
        await Expect(weatherPane).ToHaveCountAsync(0);
        await Expect(page.Locator("#pane-list a[href='./p/today']")).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task TheBrandLinkLeadsToGetStartedWithoutSources(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(new Fixture { Designs = DesignsFor(style) }, width, "/connections", isolated: true);
        var page = context.Pages.Single();

        // Act
        await page.GetByRole(AriaRole.Link, new() { Name = "Taylor OS", Exact = true }).PressAsync("Enter");

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/"));
        await Expect(GetStarted(page)).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task TodayWithOnlyWeatherShowsWeatherWithoutNeedsYouOrTheAgenda(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(WithSources("weather", style), width, path: null, isolated: true);
        var page = context.Pages.Single();

        // Act
        await OpenTodayAsync(page, host.Origin);

        // Assert
        await Expect(page.Locator("#weather-today-title")).ToBeVisibleAsync();
        await Expect(page.Locator("#today-needs-you-heading")).ToHaveCountAsync(0);
        await AssertConfiguredAsync(page, width, expectAgenda: false);
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task TodayWithOnlyMailShowsNeedsYouWithoutCalendarPlaceholdersOrWeather(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(WithSources("mail", style), width, path: null, isolated: true);
        var page = context.Pages.Single();

        // Act
        await OpenTodayAsync(page, host.Origin);

        // Assert
        await Expect(page.Locator("#today-needs-you-heading")).ToBeVisibleAsync();
        await Expect(page.Locator("#weather-today-title")).ToHaveCountAsync(0);
        await AssertConfiguredAsync(page, width, expectAgenda: false);
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task TodayWithEveryKindOfSourceUsesTheDefaultTwoRowLayout(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(WithSources("all", style), width, path: null, isolated: true);
        var page = context.Pages.Single();

        // Act
        await OpenTodayAsync(page, host.Origin);

        // Assert
        await AssertConfiguredAsync(page, width, expectAgenda: true);
        await Expect(page.Locator("#today-needs-you-heading, #weather-today-title")).ToHaveCountAsync(2);
        await Expect(page.Locator(".now-next__links a")).ToHaveCountAsync(1);
        var defaultRows = page.Locator(".page-layout.page-style-grid .page-layout__row");
        await Expect(defaultRows).ToHaveCountAsync(2);
        await Expect(defaultRows.Nth(0).Locator("#today-now-next-heading")).ToBeVisibleAsync();
        await Expect(defaultRows.Nth(0).Locator(".today-sources-toggle")).ToBeVisibleAsync();
        var defaultColumns = defaultRows.Nth(1).Locator(".page-layout__column");
        await Expect(defaultColumns.Nth(0).Locator("#today-needs-you-heading")).ToBeVisibleAsync();
        await Expect(defaultColumns.Nth(1).GetByRole(AriaRole.Region, new() { Name = "Today’s timeline" })).ToContainTextAsync("Review");
        await Expect(page.Locator(".now-next__links").GetByRole(AriaRole.Button, new() { Name = "Open Calendar" })).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(BehaviorsAndSources))]
    public async Task TodaysAddSourcesEntryOpensAndTakesFocusFromTheKeyboard(int width, string style, string sources)
    {
        // Arrange
        await using var context = await OpenAsync(WithSources(sources, style), width, path: null, isolated: true);
        var page = context.Pages.Single();
        await OpenTodayAsync(page, host.Origin);
        var entry = page.Locator(".today-add-sources");
        var connect = entry.GetByRole(AriaRole.Link, new() { Name = "Connect an account" });
        await entry.Locator("summary").FocusAsync();

        // Act
        await page.Keyboard.PressAsync("Enter");
        var opened = await connect.IsVisibleAsync();
        await page.Keyboard.PressAsync("Tab");

        // Assert
        Assert.True(opened);
        await Expect(connect).ToBeFocusedAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task ACustomThreeColumnLayoutStacksOnPhonesAndSitsSideBySideWhenWider(int width, string style)
    {
        // Arrange
        await using var context = await OpenAsync(WithCustomLayout(style), width, path: null, isolated: true);
        var page = context.Pages.Single();

        // Act
        await OpenTodayAsync(page, host.Origin);

        // Assert
        var columns = page.Locator(".page-layout__column");
        await Expect(columns).ToHaveCountAsync(3);
        var boxes = await Task.WhenAll(Enumerable.Range(0, 3).Select(index => columns.Nth(index).BoundingBoxAsync()));
        Assert.All(boxes, box => Assert.NotNull(box));
        var (first, second, third) = (boxes[0]!, boxes[1]!, boxes[2]!);
        Assert.InRange(Math.Abs(first.Width - second.Width), 0, 1);
        Assert.InRange(Math.Abs(first.Width - third.Width), 0, 1);
        if (width < 600)
        {
            Assert.Equal(first.X, second.X);
            Assert.Equal(first.X, third.X);
            Assert.True(first.Y < second.Y && second.Y < third.Y);
        }
        else
        {
            Assert.Equal(first.Y, second.Y);
            Assert.Equal(first.Y, third.Y);
            Assert.True(first.X < second.X && second.X < third.X);
        }
    }

    [BrowserTheory]
    [MemberData(nameof(Designs))]
    public async Task RemovingWeatherFromACustomLayoutDropsItsColumnAndWidensTheRest(int width, string style)
    {
        // Arrange
        var fixture = WithCustomLayout(style);
        await using var context = await OpenAsync(fixture, width, path: null, isolated: true);
        var page = context.Pages.Single();
        await OpenTodayAsync(page, host.Origin);
        var columns = page.Locator(".page-layout__column");
        var before = (await columns.First.BoundingBoxAsync())!;

        // Act
        fixture.ChangePlaces([]);

        // Assert
        await Expect(page.Locator(".page-layout #weather-today-title")).ToHaveCountAsync(0);
        await Expect(page.Locator(".page-layout__column:visible")).ToHaveCountAsync(2);
        if (width >= 600)
            Assert.True((await columns.First.BoundingBoxAsync())!.Width > before.Width);
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task RestoringWeatherBringsItsCustomLayoutColumnBack(int width, string style)
    {
        // Arrange
        var fixture = WithCustomLayout(style);
        await using var context = await OpenAsync(fixture, width, path: null, isolated: true);
        var page = context.Pages.Single();
        await OpenTodayAsync(page, host.Origin);
        fixture.ChangePlaces([]);
        await page.Locator(".page-layout #weather-today-title").WaitForAsync(new() { State = WaitForSelectorState.Detached });

        // Act
        fixture.ChangePlaces([Place]);

        // Assert
        await Expect(page.Locator(".page-layout #weather-today-title")).ToBeVisibleAsync();
        await Expect(page.Locator(".page-layout__column:visible")).ToHaveCountAsync(3);
    }

    [BrowserTheory]
    [MemberData(nameof(BehaviorsAndRoutes))]
    public async Task ReaderAndSettingsRoutesIncludingOldAddressesOpenTheirPanes(int width, string style, string path, string title)
    {
        // Arrange
        await using var context = await OpenAsync(WithCustomLayout(style), width, path: null, isolated: true);
        var page = context.Pages.Single();

        // Act
        await page.GotoAsync(Url(path));

        // Assert
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = title }).First).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [InlineData(1280)]
    public async Task ThePrerenderedDashboardStaysVisibleWhileTheCircuitOpensItsUser(int width)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.CircuitOpening.Clear();
        await using var context = await OpenAsync(fixture, width, path: null);
        var page = context.Pages.Single();
        var circuitStarted = page.WaitForWebSocketAsync();

        // Act
        await page.GotoAsync(Url("/"));
        await circuitStarted;
        await page.WaitForTimeoutAsync(1000);

        // Assert
        // While the circuit's user is still opening, the interactive root holds its first render over the prerendered page.
        await Expect(GetStarted(page)).ToBeVisibleAsync();
        await Expect(page.Locator(".user-loading")).ToHaveCountAsync(0);
        await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [InlineData(1280)]
    public async Task TheDashboardBecomesInteractiveOnceTheCircuitsUserOpens(int width)
    {
        // Arrange
        var fixture = new Fixture();
        fixture.CircuitOpening.Clear();
        await using var context = await OpenAsync(fixture, width, path: null);
        var page = context.Pages.Single();
        var circuitStarted = page.WaitForWebSocketAsync();
        await page.GotoAsync(Url("/"));
        await circuitStarted;

        // Act
        fixture.CircuitOpening.Release();
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        await Expect(GetStarted(page)).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(DesignsAndSkiPaths))]
    public async Task SkiOnlyOwnersGetTodayWithoutTheNewspaper(int width, string style, string path)
    {
        // Arrange
        await using var context = await OpenAsync(SkiOnly(style), width, path: null, isolated: true);
        var page = context.Pages.Single();

        // Act
        await GoToAsync(page, path);

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(TodayPane(page)).ToHaveCountAsync(1);
        await Expect(NewspaperPane(page)).ToHaveCountAsync(0);
        await Expect(PaperLink(page)).ToHaveCountAsync(0);
        await Expect(SkiConditions(page)).ToContainTextAsync(Resort.Name);
        await AssertNoGapsAsync(page, width);
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task RemovingTheOnlyResortRemovesTodayAndSkiConditions(int width, string style)
    {
        // Arrange
        var fixture = SkiOnly(style);
        await using var context = await OpenAsync(fixture, width, "/", isolated: true);
        var page = context.Pages.Single();

        // Act
        fixture.ChangeSkiResort(saved: false);

        // Assert
        await Expect(TodayPane(page)).ToHaveCountAsync(0);
        await Expect(SkiConditions(page)).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task SavingAResortAgainBringsTodayBackWithoutTheNewspaper(int width, string style)
    {
        // Arrange
        var fixture = SkiOnly(style);
        await using var context = await OpenAsync(fixture, width, "/", isolated: true);
        var page = context.Pages.Single();
        fixture.ChangeSkiResort(saved: false);
        await TodayPane(page).WaitForAsync(new() { State = WaitForSelectorState.Detached });

        // Act
        fixture.ChangeSkiResort(saved: true);

        // Assert
        await Expect(TodayPane(page)).ToHaveCountAsync(1);
        await Expect(NewspaperPane(page)).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task AWeatherPlaceBesideAResortAddsTheNewspaper(int width, string style)
    {
        // Arrange
        var fixture = SkiOnly(style);
        await using var context = await OpenAsync(fixture, width, "/", isolated: true);
        var page = context.Pages.Single();

        // Act
        fixture.ChangePlaces([Place]);

        // Assert
        await Expect(NewspaperPane(page)).ToHaveCountAsync(1);
        await Expect(PaperLink(page)).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(Behaviors))]
    public async Task RemovingTheResortKeepsTodayAndTheNewspaperWhileAWeatherPlaceRemains(int width, string style)
    {
        // Arrange
        var fixture = SkiOnly(style);
        await using var context = await OpenAsync(fixture, width, "/", isolated: true);
        var page = context.Pages.Single();
        fixture.ChangePlaces([Place]);
        await NewspaperPane(page).WaitForAsync(new() { State = WaitForSelectorState.Attached });

        // Act
        fixture.ChangeSkiResort(saved: false);

        // Assert
        await Expect(SkiConditions(page)).ToHaveCountAsync(0);
        await Expect(TodayPane(page)).ToHaveCountAsync(1);
        await Expect(NewspaperPane(page)).ToHaveCountAsync(1);
    }

    private static TheoryData<int, string, string> Cross(TheoryData<int, string> designs, params string[] values)
    {
        var data = new TheoryData<int, string, string>();
        foreach (var row in designs)
        {
            foreach (var value in values)
                data.Add((int)row[0], (string)row[1], value);
        }
        return data;
    }

    private static FakeDesignStyles DesignsFor(string style)
    {
        var designs = new FakeDesignStyles();
        designs.Save(Guid.Parse(FixtureAuthentication.Owner), style);
        return designs;
    }

    private static Fixture SavedSources(string style)
    {
        var list = new NewsOpmlListView(Guid.NewGuid(), "https://news.example.test/list.opml", "Fixture list", null, null);
        var traffic = Substitute.For<ITrafficSettingsInputs>();
        traffic.ReadAsync(Arg.Any<CancellationToken>()).Returns(new TrafficSettingsData(
            [new("offline", "Fixture catalog", false)],
            [new(1, "offline", "7", "Fixture camera", false) { SourceName = "Fixture catalog" }]));
        return new Fixture
        {
            Designs = DesignsFor(style),
            Accounts = { Accounts = [Account] },
            Places = [Place],
            Feeds = [Feed with { OpmlListId = list.Id, IsPaused = true }],
            OpmlLists = [list],
            Traffic = traffic,
        };
    }

    private static Fixture AssistantNeedingAttention() =>
        new() { ShowProviderSettings = true, AssistantPreviouslyEnabled = true, DailyEditionEnabled = true };

    private static Fixture WithSources(string sources, string style)
    {
        var fixture = new Fixture { Designs = DesignsFor(style) };
        if (sources is "weather" or "all")
            fixture.Places = [Place];
        if (sources is "mail" or "all")
        {
            fixture.Accounts.Accounts = [Account];
            fixture.Inbox = new([Mailbox], new(PaneInboxGroup.NeedsYou, 0, []));
        }
        if (sources is "all")
        {
            fixture.Feeds = [Feed];
            fixture.Calendars = [new("fixture", "Fixture account", new CalendarSnapshot(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(8),
                [new ProviderCalendar("work", "Work", [new("Review", null, "Review", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5),
                    null, null, "busy", "accepted", false)])]), [], DateTimeOffset.UtcNow)];
        }
        return fixture;
    }

    private static Fixture WithCustomLayout(string style)
    {
        var fixture = WithSources("all", style);
        fixture.Layout = new([new PageRow([
            new PageColumn(["today-needs-you"]), new PageColumn(["today-now-next", "today-agenda"]), new PageColumn(["weather-today"]),
        ])]);
        return fixture;
    }

    private static Fixture SkiOnly(string style) => new() { Designs = DesignsFor(style), ShowSki = true, SkiResortSaved = true };

    /// <summary>
    /// Opens a browser context on the host app for <paramref name="fixture"/>'s configuration, as the fixture owner. An
    /// isolated context blocks service workers and requests to other origins.
    /// </summary>
    private async Task<IBrowserContext> OpenAsync(Fixture fixture, int width, string? path, bool isolated = false)
    {
        var origin = await host.UseAsync(fixture);
        var context = await chromium.NewContextAsync(new()
        {
            ViewportSize = new() { Width = width, Height = 850 },
            ServiceWorkers = isolated ? ServiceWorkerPolicy.Block : ServiceWorkerPolicy.Allow,
        });
        await context.ServeSubresourcesAsync(origin);
        var page = await context.NewPageAsync();
        if (isolated)
        {
            await page.RouteAsync("**/*", route => new Uri(route.Request.Url).Authority == origin.Authority
                ? route.FallbackAsync() : route.AbortAsync());
        }
        if (path is not null)
            await GoToAsync(page, path);
        return context;
    }

    private async Task GoToAsync(IPage page, string path)
    {
        await page.GotoAsync(Url(path));
        await page.WaitForDashboardNavigationReadyAsync();
    }

    private Task OpenConnectionAsync(IPage page, string group) => GoToAsync(page, "/connections/" + group);

    private string Url(string path) => new Uri(host.Origin, path).AbsoluteUri;

    private static Task<bool> IsFocusedAsync(ILocator locator) =>
        locator.EvaluateAsync<bool>("element => element === document.activeElement");

    private static ILocator GetStarted(IPage page) => page.GetByRole(AriaRole.Heading, new() { Name = "Get started", Level = 2 });

    private static ILocator AssistantService(IPage page) =>
        page.GetByRole(AriaRole.Region, new() { Name = "AI and assistance", Exact = true })
            .GetByRole(AriaRole.Link, new() { Name = "Fixture assistant Off" });

    private static ILocator AssistantAttention(IPage page) =>
        page.Locator(".connections-attention").GetByRole(AriaRole.Link, new() { Name = "Fixture assistant", Exact = false });

    private static ILocator Navigation(IPage page) =>
        page.GetByRole(AriaRole.Navigation, new() { Name = "Dashboard navigation", IncludeHidden = true });

    private static ILocator NavigationLink(IPage page, string name) =>
        Navigation(page).GetByRole(AriaRole.Link, new() { Name = name, Exact = true, IncludeHidden = true });

    private static ILocator FollowANewsFeed(IPage page) => page.Locator("main").GetByRole(AriaRole.Link, new() { Name = "Follow a news feed" });

    private static ILocator TodayPane(IPage page) => page.Locator("#pane-list a[href='./p/today']");

    private static ILocator NewspaperPane(IPage page) => page.Locator("#pane-list a[href='./p/newspaper'], #pane-list a[href='./newspaper']");

    private static ILocator PaperLink(IPage page) =>
        page.GetByRole(AriaRole.Link, new() { Name = "Open The Today Paper", IncludeHidden = true });

    private static ILocator SkiConditions(IPage page) => page.GetByRole(AriaRole.Region, new() { Name = "Ski conditions" });

    private static async Task OpenNavigationAsync(IPage page, bool phone)
    {
        if (!phone)
            return;
        await page.Locator(".pane-list-toggle").PressAsync("Enter");
        await Expect(page.Locator("#pane-list")).ToBeVisibleAsync();
    }

    // On a phone the selected connection is a sheet that Escape dismisses; on a desktop the list stays beside it and the
    // Connections entry leads back to the list.
    private static async Task CloseConnectionAsync(IPage page, int width)
    {
        if (width <= 896)
        {
            await Expect(page.Locator(".pane-layout__detail:popover-open .pane-layout__sheet-title")).ToBeFocusedAsync();
            await page.Keyboard.PressAsync("Escape");
        }
        else
        {
            await Expect(page.GetByRole(AriaRole.Navigation, new() { Name = "Breadcrumb" })).ToHaveCountAsync(0);
            await page.GetByRole(AriaRole.Navigation, new() { Name = "Dashboard navigation" })
                .GetByRole(AriaRole.Link, new() { Name = "Connections", Exact = true }).PressAsync("Enter");
        }
    }

    private static async Task OpenTodayAsync(IPage page, Uri origin)
    {
        await page.GotoAsync(new Uri(origin, "/").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();
        await Expect(page.Locator(".page-layout.page-style-grid")).ToBeVisibleAsync();
        await Expect(page.Locator(".today-skeleton, [aria-busy=true]")).ToHaveCountAsync(0);
    }

    private static async Task AssertConfiguredAsync(IPage page, int width, bool expectAgenda)
    {
        await Expect(page.Locator("#today-setup-heading")).ToHaveCountAsync(0);
        await Expect(page.Locator("a[href='today/paper']")).ToHaveCountAsync(1);
        await Expect(page.Locator("#today-now-next-heading")).ToHaveCountAsync(expectAgenda ? 1 : 0);
        await Expect(page.Locator("#today-agenda-heading")).ToHaveCountAsync(expectAgenda ? 1 : 0);
        await AssertNoGapsAsync(page, width);
    }

    private static async Task AssertNoGapsAsync(IPage page, int width)
    {
        Assert.True(await page.EvaluateAsync<int>("document.documentElement.scrollWidth") <= width);
        Assert.Equal(0, await page.EvaluateAsync<int>("""
            [...document.querySelectorAll('.dashboard-shell a[href^="#"]')]
                .filter(link => link.getAttribute('href').length > 1 && !document.getElementById(link.getAttribute('href').slice(1))).length
            """));
        // A visible region always holds something visible, so a hidden section leaves no empty block behind.
        Assert.Equal(0, await page.EvaluateAsync<int>("""
            [...document.querySelectorAll('.pane-controls > div, .pane-controls__intro')]
                .filter(region => region.getBoundingClientRect().height > 0
                    && ![...region.children].some(child => child.getBoundingClientRect().height > 0)).length
            """));
    }

    internal sealed record Shape(bool ShowSki, bool Traffic, bool ProviderSettings);

    /// <summary>
    /// Serves the dashboard for the class, starting one app for each service composition the tests use the first time a
    /// test needs it. Each test then chooses the sources the fixture owner has; xUnit runs a class's tests one at a time, so
    /// they don't share that state concurrently.
    /// </summary>
    public sealed class Host : IAsyncLifetime
    {
        private readonly Dictionary<Shape, WebApplication> _apps = [];

        internal Fixture Current { get; private set; } = new();
        internal Uri Origin { get; private set; } = null!;

        internal async Task<Uri> UseAsync(Fixture fixture)
        {
            Current = fixture;
            var shape = new Shape(fixture.ShowSki, fixture.Traffic is not null, fixture.ShowProviderSettings);
            if (!_apps.TryGetValue(shape, out var app))
                _apps[shape] = app = await StartAsync(this, shape);
            return Origin = new Uri(app.Urls.Single());
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            foreach (var app in _apps.Values)
                await app.DisposeAsync();
        }
    }

    private static async Task<WebApplication> StartAsync(Host host, Shape shape)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(App).Assembly.GetName().Name,
            EnvironmentName = "Development",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0").UseStaticWebAssets();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("fixture", _ => { });
        builder.Services.AddAuthorizationBuilder().AddPolicy(OwnerIdentity.Policy, policy => policy.RequireAuthenticatedUser());
        builder.Services.AddAntiforgery();
        builder.TayOs.AddTodayAccountSource<IInboxChangesFeature>().AddTodaySourceRequirement<FixtureWeatherSource>();
        builder.Services.AddPaneNotifications().AddBrowserLocalePreferences()
            .AddPaneView<TodayPaneView>().AddPaneView<CustomPagePaneView>().AddPaneView<OnboardingPaneView>().AddPaneView<WeatherPaneView>()
            .AddPaneView<NewsPaneView>()
            .AddPaneView<TayOs.Components.Panes.Settings.ConnectionsPaneView>().AddSettingsSection<AccountsSection>().AddSettingsSection<WeatherPlacesSection>()
            .AddSettingsSection<NewsSourcesSection>().AddPaneView<PagesPaneView>()
            .AddScoped<ConnectionGroups>().AddSingleton<IConnectionGroup, AccountConnectionGroup>()
            .AddSingleton<IConnectionGroup, WeatherConnections>().AddSingleton<IConnectionGroup, NewsConnections>();
        if (shape.ShowSki)
        {
            builder.TayOs.AddMountains();
            builder.Services.AddSingleton(Substitute.For<IDatabaseProvider>());
            builder.Services.AddPaneView<NewspaperPaneView>().AddPaneView<SkiPaneView>().AddSettingsSection<SkiResortsSection>();
        }
        if (shape.Traffic)
            builder.Services.AddSettingsSection<TrafficCamerasSection>().AddSingleton<IConnectionGroup, TrafficConnections>();
        if (shape.ProviderSettings)
        {
            var schedule = Substitute.For<ITodayPaperSchedule>();
            schedule.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns(_ =>
                new TodayPaperScheduleSettings(host.Current.DailyEditionEnabled, new TimeOnly(8, 0), "UTC", null, null));
            builder.Services.AddSingleton(schedule).AddTodayPaneInputs().AddAgentsPaneInputs();
        }
        var calendars = Substitute.For<ICalendarPaneSource>();
        calendars.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => host.Current.Calendars);
        var inbox = Substitute.For<ITodayPaneInbox>();
        inbox.GetTodayAsync(Arg.Any<CancellationToken>()).Returns(_ => host.Current.Inbox);
        var weather = Substitute.For<IWeatherPaneInputs>();
        weather.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<SavedWeatherPlace>)host.Current.Places);
        weather.ReadLatestAsync(Arg.Any<WeatherLocation>(), Arg.Any<CancellationToken>()).Returns(PlaceReadings.None);
        weather.ReadWeatherAsync(Arg.Any<WeatherLocation>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WeatherReport>(new WeatherUnavailableException()));
        weather.ReadAlertsAsync(Arg.Any<WeatherLocation>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AlertReport>(new AlertsUnavailableException()));
        var weatherSettings = Substitute.For<IWeatherSettingsInputs>();
        weatherSettings.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<SavedWeatherPlace>)host.Current.Places);
        var subscriptions = Substitute.For<INewsSubscriptionStore>();
        subscriptions.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<NewsSubscriptionView>)host.Current.Feeds);
        subscriptions.HasSourcesAsync(Arg.Any<CancellationToken>()).Returns(_ => host.Current.Feeds.Length > 0);
        subscriptions.ListOpmlAsync(Arg.Any<CancellationToken>()).Returns(_ => host.Current.OpmlLists);
        subscriptions.ReadDigestAsync(Arg.Any<CancellationToken>()).Returns([]);
        var news = Substitute.For<IUserNews>();
        news.Subscriptions.Returns(subscriptions);
        var credentials = Substitute.For<INewsCredentialSettings>();
        credentials.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        news.CredentialSettings.Returns(credentials);
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(Arg.Any<ChangeTopic>()).Returns(NullChangeToken.Singleton);

        var digest = Substitute.For<INewsDigestRuns>();
        var jobs = Substitute.For<IAgentOrchestratorService>();
        var logs = Substitute.For<IJobLogReader>();
        builder.Services.AddFixtureUsers(() =>
        {
            var user = host.Current.CreateUser();
            user.Features.Set(calendars);
            user.Features.Set(inbox);
            user.Features.Set(weather);
            user.Features.Set(weatherSettings);
            user.Features.Set<IAccountsPaneSource>(host.Current.Accounts);
            user.Features.Set(news);
            if (host.Current.Traffic is { } traffic)
                user.Features.Set(traffic);
            user.Features.Set(digest);
            user.Features.Set(jobs);
            user.Features.Set(logs);
            return user;
        }, () => host.Current.CircuitOpening.Task);
        builder.Services.AddSingleton(changes)
            .AddSingleton(new AccountPaneProviders(new Dictionary<string, AccountProvider> { ["fixture"] = Provider }))
            .AddSingleton(new TodayPaneFeatures(Mail: true, Calendar: true))
            .AddSingleton(TimeProvider.System).AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseFixtureUser();
        app.UseAntiforgery();
        app.MapStaticAssets();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        try
        {
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    internal sealed class Fixture
    {
        private static readonly IntegrationProvider Samples = new("fixture-samples", "Fixture samples")
        {
            Description = "Sample tasks, mail, calendar, news, and weather.",
            DevelopmentOnly = true
        };
        private static readonly IntegrationProvider Assistant = new("fixture-assistant", "Fixture assistant")
        {
            Description = "Helps with fixture agent runs.",
            Capabilities = [typeof(Microsoft.Extensions.AI.IChatClient)],
            RequiresSetup = true
        };
        private CancellationTokenSource _sourceChanges = new();
        private CancellationTokenSource _providerChanges = new();

        public bool ShowProviderSettings { get; init; }
        public bool AssistantPreviouslyEnabled { get; init; }
        public bool DailyEditionEnabled { get; init; }
        public bool ShowSki { get; init; }
        public bool SkiResortSaved { get; set; }
        public FakeDesignStyles? Designs { get; init; }
        public PageLayout? Layout { get; set; }
        public FixtureAccounts Accounts { get; } = new() { Providers = [Provider] };
        public CalendarAccount[] Calendars { get; set; } = [];
        public PaneInboxToday Inbox { get; set; } = new([], new(PaneInboxGroup.NeedsYou, 0, []));
        public SavedWeatherPlace[] Places { get; set; } = [];
        public NewsSubscriptionView[] Feeds { get; set; } = [];
        public NewsOpmlListView[] OpmlLists { get; init; } = [];
        public ITrafficSettingsInputs? Traffic { get; init; }
        public Gate CircuitOpening { get; } = new();

        private CustomPage TodayPage() => new("today", "Today", "clock", "grid", 0, false, Layout ?? PageLayout.Empty)
        {
            TemplateId = "today"
        };

        public void ChangePlaces(SavedWeatherPlace[] places)
        {
            Places = places;
            SourcesChanged();
        }

        public void ChangeSkiResort(bool saved)
        {
            SkiResortSaved = saved;
            SourcesChanged();
        }

        private void SourcesChanged()
        {
            using var previous = Interlocked.Exchange(ref _sourceChanges, new());
            previous.Cancel();
        }

        public ITayOsUser CreateUser()
        {
            var user = Infrastructure.TestUsers.Features(Guid.Parse(FixtureAuthentication.Owner));
            var layouts = Substitute.For<IUserPageLayouts>();
            layouts.GetAsync("today", Arg.Any<CancellationToken>()).Returns(_ => Layout);
            user.Features.Set(layouts);
            var pages = Substitute.For<IUserPages>();
            pages.Templates.Returns([TodayPaneView.PageTemplate]);
            pages.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<CustomPage>)[TodayPage()]);
            if (ShowSki)
            {
                var newspaper = new CustomPage("newspaper", "Newspaper", "paper", "newspaper", 1, false, PageLayout.Empty)
                {
                    TemplateId = "newspaper"
                };
                pages.Templates.Returns([TodayPaneView.PageTemplate, NewspaperPaneView.PageTemplate]);
                pages.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<CustomPage>)[TodayPage(), newspaper]);
                pages.GetAsync("newspaper", Arg.Any<CancellationToken>()).Returns(newspaper);
                AddSkiFeatures(user);
            }
            pages.GetAsync("today", Arg.Any<CancellationToken>()).Returns(_ => TodayPage());
            user.Features.Set(pages);
            if (Designs is not null)
                user.Features.Set(Designs.For(user.Id));
            user.ChangeToken.Returns(_ => new CancellationChangeToken(Volatile.Read(ref _sourceChanges).Token));
            var ownerChanges = Substitute.For<IUserChanges>();
            ownerChanges.Watch(Arg.Any<ChangeTopic>()).Returns(call =>
            {
                var topic = call.Arg<ChangeTopic>();
                if (topic == WeatherPaneView.SavedPlacesChanged || topic == ISkiResorts.Changed)
                    return user.ChangeToken;
                return topic == IUserProviders.Changed
                    ? new CancellationChangeToken(Volatile.Read(ref _providerChanges).Token)
                    : NullChangeToken.Singleton;
            });
            user.Features.Set(ownerChanges);
            var providers = Substitute.For<IUserProviders>();
            var choices = Providers.Select(provider => new IntegrationProviderChoice(provider, true)).ToList();
            if (ShowProviderSettings)
            {
                choices.AddRange(Enumerable.Range(1, 6).Select(i => new IntegrationProviderChoice(
                    new($"example-{i}", $"Example provider {i}") { Description = "Reads a source you select." }, true)));
                choices.Add(new(Samples, true));
                choices.Add(new(Assistant, false) { PreviouslyEnabled = AssistantPreviouslyEnabled });
                providers.SetEnabledAsync(Assistant.Id, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(call =>
                {
                    var index = choices.FindIndex(choice => choice.Provider == Assistant);
                    choices[index] = choices[index] with { Enabled = call.Arg<bool>(), PreviouslyEnabled = true };
                    using var previous = Interlocked.Exchange(ref _providerChanges, new());
                    previous.Cancel();
                    return Task.CompletedTask;
                });
                var features = Substitute.For<IIntegrationProviderFeatures>();
                features.ListAsync(Arg.Any<CancellationToken>()).Returns(new[] { "tasks", "mail", "calendar", "news", "weather" }
                    .Select(name => new IntegrationFeatureChoice(name, $"Sample {name}", false)).ToArray());
                user.Features.AddKeyed(Samples.Id, features);
            }
            providers.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<IntegrationProviderChoice>)choices);
            user.Features.Set(providers);
            foreach (var account in Accounts.Accounts)
            {
                var bound = Substitute.For<IConnectedAccount>();
                bound.Provider.Returns(new AccountProviderKind("fixture", Provider.Label));
                bound.Features.Returns(new FeatureCollection());
                bound.Features.Set(Substitute.For<IInboxChangesFeature>());
                user.Features.AddKeyed(account.Alias, bound);
            }
            foreach (var feed in Feeds)
                user.Features.AddKeyed(feed.Id.ToString(), Substitute.For<IFeedSource>());
            var places = Substitute.For<TayOs.Weather.IUserWeatherPlaces>();
            var lastKeys = Array.Empty<string>();
            places.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                var saved = Places;
                var keys = saved.Select(place => place.Location.Id.ToString()).ToArray();
                foreach (var key in lastKeys.Except(keys))
                    user.Features.RemoveKeyed<TayOs.Weather.IWeatherPlace>(key);
                lastKeys = keys;
                var bound = saved.Select(place =>
                {
                    var feature = Substitute.For<TayOs.Weather.IWeatherPlace>();
                    feature.Id.Returns(place.Location.Id);
                    user.Features.TryAddKeyed(place.Location.Id.ToString(), feature);
                    return feature;
                }).ToArray();
                return (IReadOnlyList<TayOs.Weather.IWeatherPlace>)bound;
            });
            user.Features.Set(places);
            var storedPlaces = Substitute.For<TayOs.Weather.IWeatherPlaces>();
            storedPlaces.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<TayOs.Weather.SavedWeatherPlace>>([.. Places.Select(place => new TayOs.Weather.SavedWeatherPlace(new(place.Location.Id, place.Location.City, place.Location.Region, place.Location.Country, place.Location.Latitude, place.Location.Longitude), place.Label, place.IsDefault))]));
            user.Features.Set(storedPlaces);
            return user;
        }

        private void AddSkiFeatures(ITayOsUser user)
        {
            var store = Substitute.For<ISkiResorts>();
            store.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<SavedSkiResort>)(SkiResortSaved ? [Resort] : []));
            user.Features.Set(store);
            var resort = Substitute.For<ISkiResort>();
            resort.Id.Returns(Resort.Id);
            resort.Name.Returns(Resort.Name);
            resort.Features.Returns(new FeatureCollection());
            var forecast = Substitute.For<ISnowForecastFeature>();
            var now = TimeProvider.System.GetUtcNow();
            forecast.ReadAsync(Arg.Any<CancellationToken>()).Returns(new SnowForecast(now, now, now.AddDays(1), 30, null, [], null));
            resort.Features.Set(forecast);

            IReadOnlyList<ISkiResort> ReadResorts()
            {
                if (SkiResortSaved)
                {
                    user.Features.TryAddKeyed("1", resort);
                    return [resort];
                }
                user.Features.RemoveKeyed<ISkiResort>("1");
                return [];
            }

            var hosts = Substitute.For<IUserSkiResorts>();
            hosts.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => ReadResorts());
            user.Features.Set(hosts);
            var inputs = Substitute.For<ISkiPaneInputs>();
            inputs.ReloadTopics.Returns([]);
            inputs.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => ReadResorts());
            user.Features.Set(inputs);
        }
    }

    internal sealed class FixtureWeatherSource : ITodaySourceRequirement
    {
        public async Task<bool> HasSourceAsync(ITayOsUser user, CancellationToken ct) =>
            (await user.WeatherPlaces.ListAsync(ct)).Count > 0;
    }

    internal sealed class Gate
    {
        private TaskCompletionSource _open = Opened();

        public Task Task => Volatile.Read(ref _open).Task;
        public void Clear() => Volatile.Write(ref _open, new(TaskCreationOptions.RunContinuationsAsynchronously));
        public void Release() => Volatile.Read(ref _open).TrySetResult();

        private static TaskCompletionSource Opened()
        {
            var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            open.SetResult();
            return open;
        }
    }

    internal sealed class FixtureAccounts : IAccountsPaneSource
    {
        public AccountProvider[] Providers { get; set; } = [];
        public PaneAccount[] Accounts { get; set; } = [];
        public IReadOnlyList<AccountProvider> EnabledProviders => Providers;
        public Task<PaneAccount[]> ListAsync(CancellationToken ct) => Task.FromResult(Accounts);
    }

    internal sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public static readonly string Owner = Guid.NewGuid().ToString("D");
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, Owner)], Scheme.Name)), Scheme.Name)));
    }
}
