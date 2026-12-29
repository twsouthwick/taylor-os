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
public sealed class TodaySetupBrowserTests
{
    private static readonly AccountProvider Provider = new("Fixture Mail", "/unused/connect",
        [new(ConnectedAccountAccess.MailRead, ["mail.read"])], ["openid"]);
    private static readonly PaneAccount Account = new("fixture", "Fixture account", Provider.Label, "/unused/change", "/unused/remove",
        ConnectedAccountAccess.MailRead, Provider);
    private static readonly PaneInboxMailbox Mailbox = new("fixture", "Fixture mailbox", "Fixture Mail", DateTimeOffset.UtcNow, null, false, false);
    private static readonly SavedWeatherPlace Place = new(new(1, "Portland", "Oregon", "United States", 45.52, -122.68), null, true);
    private static readonly SavedSkiResort Resort = new(1, "Fixture Mountain", 46, -121, null, null);
    private static readonly NewsSubscriptionView Feed = new(Guid.NewGuid(), "https://news.example.test/feed", "Fixture feed", null, null,
        false, null, null, 1);

    [BrowserTheory]
    [InlineData(390, "material")]
    [InlineData(1280, "material")]
    [InlineData(390, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(390, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task SavedSourcesExposeTheirManagementActions(int width, string style)
    {
        var designs = new FakeDesignStyles();
        designs.Save(Guid.Parse(FixtureAuthentication.Owner), style);
        var list = new NewsOpmlListView(Guid.NewGuid(), "https://news.example.test/list.opml", "Fixture list", null, null);
        var traffic = Substitute.For<ITrafficSettingsInputs>();
        traffic.ReadAsync(Arg.Any<CancellationToken>()).Returns(new TrafficSettingsData(
            [new("offline", "Fixture catalog", false)],
            [new(1, "offline", "7", "Fixture camera", false) { SourceName = "Fixture catalog" }]));
        await using var app = await StartAsync(new Fixture
        {
            Designs = designs,
            Accounts = { Accounts = [Account] },
            Places = [Place],
            Feeds = [Feed with { OpmlListId = list.Id, IsPaused = true }],
            OpmlLists = [list],
            Traffic = traffic,
        });
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        var origin = new Uri(app.Urls.Single());

        async Task OpenAsync(string group)
        {
            await page.GotoAsync(new Uri(origin, "/settings/connections/" + group).AbsoluteUri);
            await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync();
            await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        }

        await OpenAsync("accounts/fixture");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Remove account Fixture account" })).ToBeVisibleAsync();
        await OpenAsync("news");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Unfollow list" })).ToBeVisibleAsync();
        await OpenAsync($"news/{Feed.Id:D}");
        await Expect(page.GetByText("Added by the OPML list", new() { Exact = false })).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Resume feed" })).ToBeEnabledAsync();
        await OpenAsync("weather/1");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Remove place: Portland", Exact = false })).ToBeVisibleAsync();
        await OpenAsync("traffic-cameras/1");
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
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DisabledAssistantNeedsAttentionOnlyAfterOptInAndWithAnActiveDependency(bool previouslyEnabled, bool dailyEditionEnabled)
    {
        await using var app = await StartAsync(new Fixture
        {
            ShowProviderSettings = true,
            AssistantPreviouslyEnabled = previouslyEnabled,
            DailyEditionEnabled = dailyEditionEnabled,
        });
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1280, Height = 850 } });
        var origin = new Uri(app.Urls.Single());
        await page.Context.ServeSubresourcesAsync(origin);
        await page.GotoAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
        await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync();
        var assistance = page.GetByRole(AriaRole.Region, new() { Name = "AI and assistance", Exact = true });
        var attention = page.Locator(".connections-attention");
        await Expect(assistance.GetByRole(AriaRole.Link, new() { Name = "Fixture assistant Off" })).ToBeVisibleAsync();
        if (!previouslyEnabled || !dailyEditionEnabled)
        {
            await Expect(attention).ToHaveCountAsync(0);
            return;
        }

        var link = attention.GetByRole(AriaRole.Link, new() { Name = "Fixture assistant", Exact = false });
        await Expect(link).ToContainTextAsync("Your daily Today Paper edition needs this service.");
        await link.PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections/assistance/~s~fixture-assistant").AbsoluteUri);
        var toggle = page.GetByRole(AriaRole.Switch, new() { Name = "Fixture assistant" });
        await toggle.PressAsync("Space");
        await Expect(toggle).ToHaveAttributeAsync("aria-checked", "true");
        await Expect(attention).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [InlineData(360, "taylor")]
    [InlineData(390, "material")]
    [InlineData(1280, "material")]
    [InlineData(390, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(390, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task ConnectionServiceSetupWorksWithKeyboardInSplitViewAndSheet(int width, string style)
    {
        var designs = new FakeDesignStyles();
        designs.Save(Guid.Parse(FixtureAuthentication.Owner), style);
        await using var app = await StartAsync(new Fixture { ShowProviderSettings = true, Designs = designs });
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        var origin = new Uri(app.Urls.Single());
        await page.Context.ServeSubresourcesAsync(origin);
        await page.GotoAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
        await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        var sections = page.GetByRole(AriaRole.Navigation, new() { Name = "Settings sections" });
        await Expect(sections.GetByRole(AriaRole.Link, new() { Name = "Providers", IncludeHidden = true })).ToHaveCountAsync(0);
        var assistance = page.GetByRole(AriaRole.Region, new() { Name = "AI and assistance", Exact = true });
        var service = assistance.GetByRole(AriaRole.Link, new() { Name = "Fixture assistant Off" });
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Needs attention", Exact = true })).ToHaveCountAsync(0);
        var bounds = (await service.BoundingBoxAsync())!;
        Assert.True(bounds.Width >= 44 && bounds.Height >= 44);
        await service.PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections/assistance/~s~fixture-assistant").AbsoluteUri);
        var detailPane = page.Locator(".pane-layout__detail");
        var toggle = detailPane.GetByRole(AriaRole.Switch, new() { Name = "Fixture assistant" });
        await Expect(toggle).ToBeVisibleAsync();
        await toggle.PressAsync("Space");
        await Expect(toggle).ToHaveAttributeAsync("aria-checked", "true");
        await Expect(detailPane.GetByRole(AriaRole.Status)).ToContainTextAsync("Fixture assistant is set up.");
        await AssertNoGapsAsync(page, width);
        if (width > 896)
        {
            await Expect(sections).ToBeHiddenAsync();
            await Expect(page.Locator(".pane-layout__detail:popover-open")).ToHaveCountAsync(0);
            var list = (await page.Locator(".connections").BoundingBoxAsync())!;
            var detail = (await page.Locator(".pane-layout__detail").BoundingBoxAsync())!;
            Assert.True(detail.X >= list.X + list.Width);
        }
        else
            await Expect(page.GetByRole(AriaRole.Dialog, new() { Name = "Fixture assistant" })).ToBeVisibleAsync();
        if (width <= 896)
            await page.Keyboard.PressAsync("Escape");
        else
            await CloseConnectionAsync(page, width);
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
        var samples = page.GetByRole(AriaRole.Region, new() { Name = "Development samples", Exact = true });
        await samples.GetByRole(AriaRole.Link, new() { Name = "Fixture samples", Exact = false }).PressAsync("Enter");
        await Expect(detailPane.GetByRole(AriaRole.Switch)).ToHaveCountAsync(5);
        await Expect(detailPane.GetByRole(AriaRole.Switch, new() { Name = "Fixture samples" })).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [InlineData(390, "material")]
    [InlineData(1280, "material")]
    [InlineData(390, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(390, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task TodayShowsOnlyUsefulSectionsForEachFixture(int width, string style)
    {
        var designs = new FakeDesignStyles();
        designs.Save(Guid.Parse(FixtureAuthentication.Owner), style);
        var fixture = new Fixture { Designs = designs };
        await using var app = await StartAsync(fixture);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new()
        {
            ViewportSize = new() { Width = width, Height = 850 },
            ServiceWorkers = ServiceWorkerPolicy.Block
        });
        var origin = new Uri(app.Urls.Single());
        await page.Context.ServeSubresourcesAsync(origin);
        await page.RouteAsync("**/*", route => new Uri(route.Request.Url).Authority == origin.Authority
            ? route.FallbackAsync() : route.AbortAsync());

        // Zero sources: the root lands in onboarding, with one-action setup links and no Today link.
        await page.GotoAsync(new Uri(origin, "/").AbsoluteUri);
        await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Get started", Level = 2 })).ToBeVisibleAsync();
        await Expect(page.Locator("#pane-list [aria-current=true]")).ToHaveTextAsync("Get started");
        await Expect(page.Locator("#pane-list a[href='./p/today'], .page-layout")).ToHaveCountAsync(0);
        var addAccount = page.GetByRole(AriaRole.Link, new() { Name = "Add account", Exact = true });
        var followFeed = page.GetByRole(AriaRole.Link, new() { Name = "Follow a feed", Exact = true });
        var addPlace = page.GetByRole(AriaRole.Link, new() { Name = "Add a weather place", Exact = true });
        await addAccount.FocusAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(addPlace).ToBeFocusedAsync();
        Assert.Equal("solid", await addPlace.EvaluateAsync<string>("link => getComputedStyle(link).outlineStyle"));
        await page.Keyboard.PressAsync("Tab");
        await Expect(followFeed).ToBeFocusedAsync();
        await AssertNoGapsAsync(page, width);

        // The first saved source leaves onboarding for Today, and removing it brings Get started back.
        var getStarted = page.Locator("#pane-list a[href='./get-started']");
        fixture.ChangePlaces([Place]);
        await Expect(page.Locator("#pane-list [aria-current=true]")).ToHaveTextAsync("Today");
        await Expect(getStarted).ToHaveCountAsync(0);
        await Expect(page.Locator(".onboarding-progress")).ToHaveCountAsync(0);
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/").AbsoluteUri);
        fixture.ChangePlaces([]);
        await Expect(getStarted).ToHaveCountAsync(1);

        // A hidden reader's route explains itself and leads to its Settings section, without a link to the hidden Today.
        await page.GotoAsync(new Uri(origin, "/weather").AbsoluteUri);
        await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync();
        var unavailable = page.Locator("section.pane-unavailable");
        await Expect(unavailable.GetByRole(AriaRole.Heading, new() { Name = "Weather isn't available yet" })).ToBeVisibleAsync();
        await Expect(unavailable.GetByRole(AriaRole.Link)).ToHaveCountAsync(1);
        await AssertNoGapsAsync(page, width);
        await unavailable.GetByRole(AriaRole.Link, new() { Name = "Set up Weather in Settings" }).PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections/weather/add").AbsoluteUri);
        await page.GoBackAsync();
        await Expect(unavailable.GetByRole(AriaRole.Heading, new() { Name = "Weather isn't available yet" })).ToBeVisibleAsync();
        await page.GotoAsync(new Uri(origin, "/").AbsoluteUri);
        // Wait for the interactive dashboard; a key press on the prerendered link can be lost while the circuit starts.
        await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync();

        await addPlace.PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections/weather/add").AbsoluteUri);
        await Expect(page.GetByLabel("City or postal code", new() { Exact = true })).ToBeVisibleAsync();
        await AssertSettingsKeyboardAsync(page, origin, width);

        // The first source adds Today and its reader without moving the owner out of Settings.
        var weatherPane = page.Locator("#pane-list a[href='./weather']");
        var todayPane = page.Locator("#pane-list a[href='./p/today']");
        await Expect(weatherPane).ToHaveCountAsync(0);
        fixture.ChangePlaces([Place]);
        await Expect(weatherPane).ToHaveCountAsync(1);
        await Expect(todayPane).ToHaveCountAsync(1);
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
        fixture.ChangePlaces([]);
        await Expect(weatherPane).ToHaveCountAsync(0);
        await Expect(todayPane).ToHaveCountAsync(0);

        await page.GetByRole(AriaRole.Link, new() { Name = "Taylor OS", Exact = true }).PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/").AbsoluteUri);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Get started", Level = 2 })).ToBeVisibleAsync();

        // Weather only works without a mailbox, and setup discovery moves to a compact entry.
        fixture.Places = [Place];
        await OpenTodayAsync(page, origin);
        await Expect(page.Locator("#weather-today-title")).ToBeVisibleAsync();
        await AssertConfiguredAsync(page, width, expectAgenda: false);
        await Expect(page.Locator("#today-needs-you-heading")).ToHaveCountAsync(0);

        // Mail only: no calendar placeholders or jumps.
        fixture.Places = [];
        fixture.Accounts.Accounts = [Account];
        fixture.Inbox = new([Mailbox], new(PaneInboxGroup.NeedsYou, 0, []));
        await OpenTodayAsync(page, origin);
        await Expect(page.Locator("#today-needs-you-heading")).ToBeVisibleAsync();
        await AssertConfiguredAsync(page, width, expectAgenda: false);
        await Expect(page.Locator("#weather-today-title")).ToHaveCountAsync(0);

        // Every kind of source.
        fixture.Places = [Place];
        fixture.Feeds = [Feed];
        fixture.Calendars = [new("fixture", "Fixture account", new CalendarSnapshot(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(8),
            [new ProviderCalendar("work", "Work", [new("Review", null, "Review", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5),
                null, null, "busy", "accepted", false)])]), [], DateTimeOffset.UtcNow)];
        await OpenTodayAsync(page, origin);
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

        fixture.Layout = new([new PageRow([
            new PageColumn(["today-needs-you"]), new PageColumn(["today-now-next", "today-agenda"]), new PageColumn(["weather-today"]),
        ])]);
        await OpenTodayAsync(page, origin);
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

        fixture.ChangePlaces([]);
        await Expect(page.Locator(".page-layout #weather-today-title")).ToHaveCountAsync(0);
        await Expect(page.Locator(".page-layout__column:visible")).ToHaveCountAsync(2);
        if (width >= 600)
            Assert.True((await columns.First.BoundingBoxAsync())!.Width > first.Width);

        fixture.ChangePlaces([Place]);
        await Expect(page.Locator(".page-layout #weather-today-title")).ToBeVisibleAsync();
        await Expect(page.Locator(".page-layout__column:visible")).ToHaveCountAsync(3);

        foreach (var (path, title) in new[] { ("/weather", "Weather"), ("/news", "News"), ("/settings/connections", "Connections") })
        {
            await page.GotoAsync(new Uri(origin, path).AbsoluteUri);
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = title }).First).ToBeVisibleAsync();
        }
    }

    private static async Task AssertSettingsKeyboardAsync(IPage page, Uri origin, int width)
    {
        var sections = page.GetByRole(AriaRole.Navigation, new() { Name = "Settings sections" });
        var phone = width <= 896;
        await CloseConnectionAsync(page, width);
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
        if (phone)
        {
            await page.Locator("main").GetByRole(AriaRole.Link, new() { Name = "Settings", Exact = true }).PressAsync("Enter");
            await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings").AbsoluteUri);
        }

        var connections = sections.GetByRole(AriaRole.Link, new() { Name = "Connections" });
        var pages = sections.GetByRole(AriaRole.Link, new() { Name = "Pages", Exact = true });
        var appearance = sections.GetByRole(AriaRole.Link, new() { Name = "Appearance" });
        Assert.True(await page.EvaluateAsync<int>("document.documentElement.scrollWidth") <= width);
        if (phone)
            Assert.True((await connections.BoundingBoxAsync())?.Height >= 44);
        await connections.FocusAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(pages).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(appearance).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Shift+Tab");
        await Expect(pages).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/pages").AbsoluteUri);
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "New page", Exact = true })).ToBeVisibleAsync();
        if (phone)
            await page.Locator("main").GetByRole(AriaRole.Link, new() { Name = "Settings", Exact = true }).PressAsync("Enter");
        await connections.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
        if (phone)
            await Expect(sections).ToBeHiddenAsync();
        else
            await Expect(connections).ToHaveAttributeAsync("aria-current", "page");

        var follow = page.Locator("main").GetByRole(AriaRole.Link, new() { Name = "Follow a news feed" });
        await follow.PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections/news/add").AbsoluteUri);
        await Expect(page.GetByLabel("Feed URL", new() { Exact = true })).ToBeVisibleAsync();
        if (phone)
            await Expect(page.Locator(".pane-layout__detail:popover-open .pane-layout__sheet-title")).ToBeFocusedAsync();
        else
            await Expect(sections).ToBeHiddenAsync();
        Assert.True(await page.EvaluateAsync<int>("document.documentElement.scrollWidth") <= width);
        await page.GoBackAsync();
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
        await Expect(page.Locator(".pane-layout__detail:popover-open")).ToHaveCountAsync(0);
        await Expect(follow).ToBeVisibleAsync();
        await page.GoForwardAsync();
        await Expect(page.GetByLabel("Feed URL", new() { Exact = true })).ToBeVisibleAsync();
        await CloseConnectionAsync(page, width);
        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
    }

    // On a phone the selected connection is a sheet that Escape dismisses; on a desktop the breadcrumb leads back to the list.
    private static async Task CloseConnectionAsync(IPage page, int width)
    {
        if (width <= 896)
        {
            await Expect(page.Locator(".pane-layout__detail:popover-open .pane-layout__sheet-title")).ToBeFocusedAsync();
            await page.Keyboard.PressAsync("Escape");
        }
        else
        {
            var breadcrumb = page.GetByRole(AriaRole.Navigation, new() { Name = "Breadcrumb" });
            await Expect(breadcrumb).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"^\s*Settings\s*›\s*Connections\s*$"));
            await breadcrumb.GetByRole(AriaRole.Link, new() { Name = "Connections" }).PressAsync("Enter");
        }
    }

    private static async Task OpenTodayAsync(IPage page, Uri origin)
    {
        await page.GotoAsync(new Uri(origin, "/").AbsoluteUri);
        await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync();
        await Expect(page.Locator(".page-layout.page-style-grid")).ToBeVisibleAsync();
        await Expect(page.Locator(".today-skeleton, [aria-busy=true]")).ToHaveCountAsync(0);
    }

    private static async Task AssertConfiguredAsync(IPage page, int width, bool expectAgenda)
    {
        await Expect(page.Locator("#today-setup-heading")).ToHaveCountAsync(0);
        var entry = page.Locator(".today-add-sources");
        await entry.Locator("summary").FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(entry.GetByRole(AriaRole.Link, new() { Name = "Connect an account" })).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(entry.GetByRole(AriaRole.Link, new() { Name = "Connect an account" })).ToBeFocusedAsync();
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

    [BrowserTheory]
    [InlineData(1280)]
    public async Task ThePrerenderedDashboardStaysVisibleWhileTheCircuitOpensItsUser(int width)
    {
        var fixture = new Fixture();
        fixture.CircuitOpening.Clear();
        await using var app = await StartAsync(fixture);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        var origin = new Uri(app.Urls.Single());
        await page.Context.ServeSubresourcesAsync(origin);
        var circuitStarted = page.WaitForWebSocketAsync();

        await page.GotoAsync(new Uri(origin, "/").AbsoluteUri);
        await circuitStarted;
        var heading = page.GetByRole(AriaRole.Heading, new() { Name = "Get started", Level = 2 });
        await Expect(heading).ToBeVisibleAsync();

        // While the circuit's user is still opening, the interactive root holds its first render over the prerendered page.
        await page.WaitForTimeoutAsync(1000);
        await Expect(heading).ToBeVisibleAsync();
        await Expect(page.Locator(".user-loading")).ToHaveCountAsync(0);
        await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToHaveCountAsync(0);

        fixture.CircuitOpening.Release();
        await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync();
        await Expect(heading).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [InlineData(390, "material")]
    [InlineData(1280, "material")]
    [InlineData(390, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(390, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task SkiOnlyOwnersGetTodayWithoutNewspaper(int width, string style)
    {
        var designs = new FakeDesignStyles();
        designs.Save(Guid.Parse(FixtureAuthentication.Owner), style);
        var fixture = new Fixture { Designs = designs, ShowSki = true, SkiResortSaved = true };
        await using var app = await StartAsync(fixture);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new()
        {
            ViewportSize = new() { Width = width, Height = 850 },
            ServiceWorkers = ServiceWorkerPolicy.Block
        });
        var origin = new Uri(app.Urls.Single());
        await page.Context.ServeSubresourcesAsync(origin);
        await page.RouteAsync("**/*", route => new Uri(route.Request.Url).Authority == origin.Authority
            ? route.FallbackAsync() : route.AbortAsync());
        var today = page.Locator("#pane-list a[href='./p/today']");
        var newspaper = page.Locator("#pane-list a[href='./p/newspaper'], #pane-list a[href='./newspaper']");
        var paper = page.GetByRole(AriaRole.Link, new() { Name = "Open The Today Paper", IncludeHidden = true });
        var ski = page.GetByRole(AriaRole.Region, new() { Name = "Ski conditions" });

        foreach (var path in new[] { "/", "/p/today", "/today" })
        {
            await page.GotoAsync(new Uri(origin, path).AbsoluteUri);
            await Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync();
            await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
            await Expect(today).ToHaveCountAsync(1);
            await Expect(newspaper).ToHaveCountAsync(0);
            await Expect(paper).ToHaveCountAsync(0);
            await Expect(ski).ToContainTextAsync(Resort.Name);
            await AssertNoGapsAsync(page, width);
        }

        fixture.ChangeSkiResort(saved: false);
        await Expect(today).ToHaveCountAsync(0);
        await Expect(ski).ToHaveCountAsync(0);

        fixture.ChangeSkiResort(saved: true);
        await Expect(today).ToHaveCountAsync(1);
        await Expect(newspaper).ToHaveCountAsync(0);
        fixture.ChangePlaces([Place]);
        await Expect(newspaper).ToHaveCountAsync(1);
        await Expect(paper).ToBeVisibleAsync();
        fixture.ChangeSkiResort(saved: false);
        await Expect(ski).ToHaveCountAsync(0);
        await Expect(today).ToHaveCountAsync(1);
        await Expect(newspaper).ToHaveCountAsync(1);
    }

    private static async Task<WebApplication> StartAsync(Fixture fixture)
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
        builder.Services.AddPaneNotifications()
            .AddPaneView<TodayPaneView>().AddPaneView<CustomPagePaneView>().AddPaneView<OnboardingPaneView>().AddPaneView<WeatherPaneView>()
            .AddPaneView<NewsPaneView>().AddPaneView<SettingsPaneView>()
            .AddSettingsSection<TayOs.Components.Panes.Settings.ConnectionsSection>().AddSettingsSection<AccountsSection>().AddSettingsSection<WeatherPlacesSection>()
            .AddSettingsSection<NewsSourcesSection>().AddSettingsSection<CustomPagesSection>().AddSettingsSection<AppearanceSection>()
            .AddScoped<ConnectionGroups>().AddSingleton<IConnectionGroup, AccountConnectionGroup>()
            .AddSingleton<IConnectionGroup, WeatherConnections>().AddSingleton<IConnectionGroup, NewsConnections>();
        if (fixture.ShowSki)
        {
            builder.TayOs.AddMountains();
            builder.Services.AddSingleton(Substitute.For<IDatabaseProvider>());
            builder.Services.AddPaneView<NewspaperPaneView>().AddPaneView<SkiPaneView>().AddSettingsSection<SkiResortsSection>();
        }
        if (fixture.Traffic is not null)
            builder.Services.AddSettingsSection<TrafficCamerasSection>().AddSingleton<IConnectionGroup, TrafficConnections>();
        if (fixture.ShowProviderSettings)
        {
            var schedule = Substitute.For<ITodayPaperSchedule>();
            schedule.ReadAsync(Arg.Any<ITayOsUser>(), Arg.Any<CancellationToken>()).Returns(
                new TodayPaperScheduleSettings(fixture.DailyEditionEnabled, new TimeOnly(8, 0), "UTC", null, null));
            builder.Services.AddSingleton(schedule).AddTodayPaneInputs().AddAgentsPaneInputs();
        }
        var calendars = Substitute.For<ICalendarPaneSource>();
        calendars.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ => fixture.Calendars);
        var inbox = Substitute.For<ITodayPaneInbox>();
        inbox.GetTodayAsync(Arg.Any<CancellationToken>()).Returns(_ => fixture.Inbox);
        var weather = Substitute.For<IWeatherPaneInputs>();
        weather.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<SavedWeatherPlace>)fixture.Places);
        weather.ReadLatestAsync(Arg.Any<WeatherLocation>(), Arg.Any<CancellationToken>()).Returns(PlaceReadings.None);
        weather.ReadWeatherAsync(Arg.Any<WeatherLocation>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WeatherReport>(new WeatherUnavailableException()));
        weather.ReadAlertsAsync(Arg.Any<WeatherLocation>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AlertReport>(new AlertsUnavailableException()));
        var weatherSettings = Substitute.For<IWeatherSettingsInputs>();
        weatherSettings.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<SavedWeatherPlace>)fixture.Places);
        var subscriptions = Substitute.For<INewsSubscriptionStore>();
        subscriptions.ListAsync(Arg.Any<CancellationToken>()).Returns(_ => (IReadOnlyList<NewsSubscriptionView>)fixture.Feeds);
        subscriptions.HasSourcesAsync(Arg.Any<CancellationToken>()).Returns(_ => fixture.Feeds.Length > 0);
        subscriptions.ListOpmlAsync(Arg.Any<CancellationToken>()).Returns(fixture.OpmlLists);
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
            var user = fixture.CreateUser();
            user.Features.Set(calendars);
            user.Features.Set(inbox);
            user.Features.Set(weather);
            user.Features.Set(weatherSettings);
            user.Features.Set<IAccountsPaneSource>(fixture.Accounts);
            user.Features.Set(news);
            if (fixture.Traffic is { } traffic)
                user.Features.Set(traffic);
            user.Features.Set(digest);
            user.Features.Set(jobs);
            user.Features.Set(logs);
            return user;
        }, () => fixture.CircuitOpening.Task);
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

    private sealed class Fixture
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

    private sealed class FixtureWeatherSource : ITodaySourceRequirement
    {
        public async Task<bool> HasSourceAsync(ITayOsUser user, CancellationToken ct) =>
            (await user.WeatherPlaces.ListAsync(ct)).Count > 0;
    }

    private sealed class Gate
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

    private sealed class FixtureAccounts : IAccountsPaneSource
    {
        public AccountProvider[] Providers { get; set; } = [];
        public PaneAccount[] Accounts { get; set; } = [];
        public IReadOnlyList<AccountProvider> EnabledProviders => Providers;
        public Task<PaneAccount[]> ListAsync(CancellationToken ct) => Task.FromResult(Accounts);
    }

    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public static readonly string Owner = Guid.NewGuid().ToString("D");
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, Owner)], Scheme.Name)), Scheme.Name)));
    }
}
