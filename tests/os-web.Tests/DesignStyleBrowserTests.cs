using System.Collections.Concurrent;
using System.Diagnostics;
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
using TayOs.Components.Panes.Agents;
using TayOs.Components.Panes.Settings;
using TayOs.Components.Panes.Ski;
using TayOs.Components.Panes.Today;
using TayOs.Data;
using TayOs.Models;
using TayOs.Mountains;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TayOs.Tests;

/// <summary>
/// The owner's design style follows their account: it's saved through the user's design store, rendered on
/// <c>&lt;html&gt;</c> before first paint and never read from or written to browser storage.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class DesignStyleBrowserTests
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();

    [BrowserTheory]
    [InlineData("material", 375)]
    [InlineData("material", 768)]
    [InlineData("material", 1280)]
    [InlineData("material", 1920)]
    [InlineData("fluent", 375)]
    [InlineData("fluent", 768)]
    [InlineData("fluent", 1280)]
    [InlineData("fluent", 1920)]
    [InlineData("cupertino", 375)]
    [InlineData("cupertino", 768)]
    [InlineData("cupertino", 1280)]
    [InlineData("cupertino", 1920)]
    public async Task AgentsSectionsFitAndCanBeOpenedWithTheKeyboard(string style, int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        designs.Save(Alice, style);
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var agents = Substitute.For<IUserAgents>();
        agents.History.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage(
        [
            new(Guid.NewGuid(), "Daily briefing with a deliberately long definition name", "3", "Scheduled", WorkItemStatus.Running,
                now.AddMinutes(-2), now.AddMinutes(-1), now, null, false, "Running."),
            new(Guid.NewGuid(), "Inbox triage", "1", "Manual", WorkItemStatus.Failed,
                now.AddHours(-1), now.AddHours(-1), now.AddMinutes(-58), now.AddMinutes(-58), false, "Failed."),
        ], 50));
        agents.PrivateAgents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage([], [], null));
        agents.Schedules.LoadAsync(Arg.Any<CancellationToken>()).Returns(new AgentSchedulesPage([], [], [], null));
        var sessions = Substitute.For<ICopilotSessionsPaneSource>();
        sessions.ListAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new(Guid.NewGuid(), "job-1", "Summarize unread mail", null, 1, "summarizer", null, CopilotSessionState.Running,
                now.AddMinutes(-5), null),
        ]);
        await using var app = await StartAsync(designs, agents, sessions: sessions);
        var origin = new Uri(app.Urls.Single());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await OpenAsync(browser, origin, Alice, new() { Width = width, Height = 850 });
        await page.RouteAsync("**/*", route => route.Request.Url.StartsWith(origin.AbsoluteUri, StringComparison.Ordinal)
            ? route.FallbackAsync() : route.AbortAsync());
        // Act
        await page.GotoAsync(new Uri(origin, "/agents").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        var sections = page.GetByRole(AriaRole.Navigation, new() { Name = "Agents sections" });
        var activity = sections.GetByRole(AriaRole.Button, new() { Name = "Activity", Exact = true });
        var myAgents = sections.GetByRole(AriaRole.Button, new() { Name = "My agents", Exact = true });
        var schedules = sections.GetByRole(AriaRole.Button, new() { Name = "Schedules", Exact = true });
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(sections.GetByRole(AriaRole.Button)).ToHaveTextAsync(["Activity", "My agents", "Schedules"]);
        await Expect(activity).ToHaveAttributeAsync("aria-current", "page");
        var summary = page.GetByRole(AriaRole.Group, new() { Name = "Activity summary" });
        var filter = page.GetByRole(AriaRole.Group, new() { Name = "Show" });
        var rows = page.Locator(".activity-row");
        await Expect(rows).ToHaveCountAsync(3);
        await Expect(rows.Locator(".activity-row__kind")).ToHaveTextAsync(["Run", "Session", "Run"]);
        await Expect(filter.GetByRole(AriaRole.Button)).ToHaveTextAsync(["All activity", "Runs", "Sessions"]);
        var targets = new[] { activity, myAgents, schedules }
            .Concat(await summary.GetByRole(AriaRole.Button).AllAsync())
            .Concat(await filter.GetByRole(AriaRole.Button).AllAsync())
            .Append(page.GetByRole(AriaRole.Button, new() { Name = "Show older runs" }));
        foreach (var target in targets)
        {
            var box = await target.BoundingBoxAsync();
            Assert.NotNull(box);
            Assert.True(box.X >= 0 && box.X + box.Width <= width + 1);
            Assert.True(box.Width >= 44 && box.Height >= 44, $"{style} at {width}px: {box.Width}×{box.Height}px");
        }
        foreach (var row in await rows.AllAsync())
        {
            Assert.True(await row.EvaluateAsync<bool>("row => row.getBoundingClientRect().right <= innerWidth + 1 && row.scrollWidth <= row.clientWidth + 1"));
        }
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= innerWidth"));
        if (Environment.GetEnvironmentVariable("TAYOS_SCREENSHOTS") is { Length: > 0 } screenshots)
            await page.ScreenshotAsync(new() { Path = Path.Combine(screenshots, $"agents-activity-{style}-{width}.png"), FullPage = true });

        var attention = summary.GetByRole(AriaRole.Button, new() { Name = "1 Needs attention" });
        await attention.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(attention).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(rows).ToHaveCountAsync(1);
        await summary.GetByRole(AriaRole.Button, new() { Name = "Clear filter: Needs attention" }).ClickAsync();
        await Expect(rows).ToHaveCountAsync(3);

        await activity.FocusAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(myAgents).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        await Expect(myAgents).ToHaveAttributeAsync("aria-current", "page");
        await Expect(page.Locator("section[aria-label='My agents']")).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(schedules).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Space");
        await Expect(schedules).ToHaveAttributeAsync("aria-current", "page");
        await Expect(page.Locator("section[aria-label='Schedules']")).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [InlineData("material", 375)]
    [InlineData("material", 768)]
    [InlineData("material", 1280)]
    [InlineData("material", 1920)]
    [InlineData("fluent", 375)]
    [InlineData("fluent", 768)]
    [InlineData("fluent", 1280)]
    [InlineData("fluent", 1920)]
    [InlineData("cupertino", 375)]
    [InlineData("cupertino", 768)]
    [InlineData("cupertino", 1280)]
    [InlineData("cupertino", 1920)]
    public async Task AgentEditorStacksRowsFitsAndMovesFocusPredictably(string style, int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        designs.Save(Alice, style);
        var agents = Substitute.For<IUserAgents>();
        agents.History.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var builtIn = new BuiltInAgentCard("fixture.brief", "1", "Fixture morning briefing", "Summarize fixture sources.", [], 0);
        var hidden = false;
        agents.PrivateAgents.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new PrivateAgentsPage([],
        [
            new("fixture.feed", "Fixture feed reader", "Reads one followed fixture feed.", "Followed feed",
                [new("feed-1", "Fixture morning feed"), new("feed-2", "Fixture evening feed with a much longer name")], false, null),
            new("fixture.notes", "Fixture notes reader", "Reads saved fixture notes.", "Plugin source", [], true, null)
        ], null) { BuiltInAgents = [builtIn with { Hidden = hidden }] });
        agents.BuiltIn.SetHiddenAsync(builtIn.Id, builtIn.Version, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                hidden = call.Arg<bool>();
                return Task.FromResult<string?>(null);
            });
        agents.Schedules.LoadAsync(Arg.Any<CancellationToken>()).Returns(new AgentSchedulesPage([], [], [], null));
        await using var app = await StartAsync(designs, agents);
        var origin = new Uri(app.Urls.Single());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await OpenAsync(browser, origin, Alice, new() { Width = width, Height = 850 });
        await page.RouteAsync("**/*", route => route.Request.Url.StartsWith(origin.AbsoluteUri, StringComparison.Ordinal)
            ? route.FallbackAsync() : route.AbortAsync());
        // Act
        await page.GotoAsync(new Uri(origin, "/agents").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        await page.GetByRole(AriaRole.Navigation, new() { Name = "Agents sections" })
            .GetByRole(AriaRole.Button, new() { Name = "My agents", Exact = true }).ClickAsync();
        var builtInButton = page.GetByRole(AriaRole.List, new() { Name = "Agent definitions" })
            .GetByRole(AriaRole.Button, new() { Name = "Fixture morning briefing (version 1) Built-in" });
        await builtInButton.PressAsync("Enter");
        await page.GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true }).PressAsync("Enter");
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Built-in agent details" }))
            .ToContainTextAsync("Any active schedules will keep running");
        await page.GetByRole(AriaRole.Button, new() { Name = "Confirm removal" }).PressAsync("Enter");
        await Expect(builtInButton).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = "New agent", Exact = true }).PressAsync("Enter");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start from a template" }).PressAsync("Enter");
        var templates = page.GetByRole(AriaRole.List, new() { Name = "Built-in templates" });
        await Expect(templates).ToContainTextAsync("Removed from My agents");
        Assert.True(await templates.EvaluateAsync<bool>("""
            list => list.scrollWidth <= list.clientWidth + 1 &&
                list.getBoundingClientRect().right <= innerWidth + 1 &&
                document.documentElement.scrollWidth <= innerWidth
            """));
        await templates.GetByRole(AriaRole.Button, new() { Name = "Add back Fixture morning briefing (version 1)" }).PressAsync("Enter");
        await Expect(builtInButton).ToHaveAttributeAsync("aria-current", "true");
        await page.GetByRole(AriaRole.Button, new() { Name = "New agent", Exact = true }).ClickAsync();
        var editor = page.Locator(".agent-editor");
        await Expect(editor.Locator(".agent-editor-row h4")).ToHaveTextAsync(["Instructions", "Tools & sources"]);
        await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Agent name" })).ToBeFocusedAsync();
        var add = page.GetByRole(AriaRole.Button, new() { Name = "Add tool", Exact = true });
        await Expect(add).ToBeDisabledAsync();

        var picker = page.GetByRole(AriaRole.Combobox, new() { Name = "Tool to add" });
        await picker.SelectOptionAsync("fixture.feed");
        await add.ClickAsync();
        var source = page.GetByRole(AriaRole.Combobox, new() { Name = "Fixture feed reader source (Followed feed)" });
        await Expect(source).ToBeFocusedAsync();
        await source.SelectOptionAsync("feed-2");
        await picker.SelectOptionAsync("fixture.notes");
        await add.ClickAsync();
        await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Fixture notes reader source (Plugin source)" })).ToBeFocusedAsync();
        await page.Locator("[data-tool-id='fixture.notes']").GetByRole(AriaRole.Checkbox, new() { Name = "Require a source to run" }).CheckAsync();
        await Expect(page.Locator("[data-state='agent-editor-summary']")).ToContainTextAsync("1 source selected.");

        await page.GetByRole(AriaRole.Button, new() { Name = "Save agent", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Enter an agent name.");
        await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Agent name" })).ToBeFocusedAsync();
        await agents.PrivateAgents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
        Assert.True(await editor.EvaluateAsync<bool>("""
            editor => editor.scrollWidth <= editor.clientWidth + 1 &&
                editor.getBoundingClientRect().right <= innerWidth + 1 &&
                document.documentElement.scrollWidth <= innerWidth
            """), $"{style} at {width}px overflows");
        foreach (var button in await editor.Locator(".agent-tool button, .agent-tool-picker button").AllAsync())
        {
            var box = await button.BoundingBoxAsync();
            Assert.NotNull(box);
            Assert.True(box.X >= 0 && box.X + box.Width <= width + 1);
        }

        await page.Locator("[data-tool-id='fixture.feed']").GetByRole(AriaRole.Button, new() { Name = "Remove Fixture feed reader" }).ClickAsync();
        await Expect(picker).ToBeFocusedAsync();
    }

    [BrowserTheory]
    [InlineData("material", 390)]
    [InlineData("material", 1440)]
    [InlineData("fluent", 390)]
    [InlineData("fluent", 1440)]
    [InlineData("cupertino", 390)]
    [InlineData("cupertino", 1440)]
    public async Task RunTreeFitsAndRestoresSelectedNode(string style, int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        designs.Save(Alice, style);
        var run = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var summary = new AgentRunSummary(run, "Root review", "2", "Manual", WorkItemStatus.Completed,
            now, now, now, now, false, "Agent run completed.");
        var child = new AgentRunNode(5, "Research", true, "1", AgentRunCallStatus.Completed)
        {
            Calls = [new(AgentRunCallStatus.Completed, now, now, 1)
                { OutputExcerpt = "<strong>Fixture excerpt</strong>", ToolCalls = 2 }]
        };
        var tree = Enumerable.Range(0, 5).Reverse().Aggregate(child, (node, depth) =>
            new AgentRunNode(depth, $"Review level {depth}", false, "2", AgentRunCallStatus.Completed) { Children = [node] });
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([summary], null));
        history.ReadAsync(run, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(summary, null, null) { Tree = tree });
        var agents = Substitute.For<IUserAgents>();
        agents.History.Returns(history);
        await using var app = await StartAsync(designs, agents);
        var origin = new Uri(app.Urls.Single());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await OpenAsync(browser, origin, Alice, new() { Width = width, Height = 850 });
        var address = new Uri(origin, $"/agents/runs/{run:D}/nodes/5").AbsoluteUri;
        // Act
        await page.GotoAsync(address);
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        var selected = page.GetByRole(AriaRole.Tree, new() { Name = "Run agent tree" }).Locator("[aria-selected=true]");
        var excerpt = page.GetByText("<strong>Fixture excerpt</strong>", new() { Exact = true });
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(selected).ToContainTextAsync("Research");
        await Expect(selected).ToHaveAttributeAsync("aria-level", "6");
        await Expect(excerpt).ToBeVisibleAsync();
        Assert.True(await selected.Locator(":scope > .agent-tree__node").EvaluateAsync<bool>("""
            node => node.getBoundingClientRect().left >= 0 &&
                node.getBoundingClientRect().right <= innerWidth + 1 &&
                node.scrollWidth <= node.clientWidth + 1
            """));
        await page.ReloadAsync();
        await page.WaitForDashboardNavigationReadyAsync();
        await Expect(selected).ToContainTextAsync("Research");
        await Expect(excerpt).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [InlineData("material", 390)]
    [InlineData("material", 1280)]
    [InlineData("fluent", 390)]
    [InlineData("fluent", 1280)]
    [InlineData("cupertino", 390)]
    [InlineData("cupertino", 1280)]
    public async Task SkiAvalancheDangerFitsAndLinksToTheAuthoritativeForecast(string style, int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        designs.Save(Alice, style);
        await using var app = await StartAsync(designs, showSki: true);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var origin = new Uri(app.Urls.Single());
        var page = await OpenAsync(browser, origin, Alice, new() { Width = width, Height = 850 });
        // Act
        await page.GotoAsync(new Uri(origin, "/ski").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        var region = page.Locator("[data-region=avalanche-danger]");
        await Expect(region.GetByText("3 - Considerable", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(region.GetByText("Summit Zone · Fixture Avalanche Center")).ToBeVisibleAsync();
        await Expect(region.Locator("time")).ToHaveCountAsync(2);
        await Expect(region.GetByRole(AriaRole.Link, new() { Name = "Full forecast for Summit Zone" }))
            .ToHaveAttributeAsync("href", "https://forecast.example/forecasts/#/summit");
        Assert.True(await region.EvaluateAsync<bool>("""
            region => region.scrollWidth <= region.clientWidth + 1 &&
                region.getBoundingClientRect().right <= window.innerWidth
            """));
    }

    [BrowserTheory]
    [InlineData("material", 390, "4px")]
    [InlineData("material", 1280, "4px")]
    [InlineData("fluent", 390, "4px")]
    [InlineData("fluent", 1280, "4px")]
    [InlineData("cupertino", 390, "10px")]
    [InlineData("cupertino", 1280, "10px")]
    public async Task DesignFollowsTheOwnerAcrossReloadsNavigationAndBrowsers(string style, int width, string fieldRadius)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        var initial = style == "fluent" ? "material" : "fluent";
        designs.Save(Alice, initial);
        await using var app = await StartAsync(designs);
        var origin = new Uri(app.Urls.Single());
        var settings = new Uri(origin, "/settings").AbsoluteUri;
        var connections = new Uri(origin, "/connections").AbsoluteUri;
        var pages = new Uri(origin, "/pages").AbsoluteUri;
        var appearance = new Uri(origin, "/settings/appearance").AbsoluteUri;
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var viewport = new ViewportSize { Width = width, Height = 850 };

        var page = await OpenAsync(browser, origin, Alice, viewport);
        Assert.Contains($"data-design=\"{initial}\"", await (await page.GotoAsync(settings))!.TextAsync());
        await page.WaitForDashboardNavigationReadyAsync();
        var design = page.GetByLabel("Design");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Account" })).ToBeVisibleAsync();
        var revision = page.Locator(".settings-revision code");
        await Expect(revision).ToHaveTextAsync(FixtureRevision[..12]);
        await page.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        var copyRevision = page.GetByRole(AriaRole.Button, new() { Name = "Copy full revision" });
        await Expect(copyRevision).ToBeEnabledAsync();
        await copyRevision.PressAsync("Enter");
        await Expect(page.GetByRole(AriaRole.Status).Filter(new() { HasText = "Revision copied." })).ToBeVisibleAsync();
        Assert.Equal(FixtureRevision, await page.EvaluateAsync<string>("navigator.clipboard.readText()"));
        await Expect(design).ToHaveValueAsync(initial);

        // Act
        await design.SelectOptionAsync(style);

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        Assert.Equal(style, designs.Saved(Alice));
        Assert.Null(await page.EvaluateAsync<string?>("localStorage.getItem('taylor-os.design')"));
        await Expect(design).ToHaveCSSAsync("border-top-left-radius", fieldRadius);
        Assert.True(await page.Locator(".settings-grid").EvaluateAsync<bool>(
            """
            (grid, desktop) => {
                const [account, appearance, about] = [...grid.children].map(card => card.getBoundingClientRect());
                const fits = document.documentElement.scrollWidth <= window.innerWidth;
                return fits && (desktop
                    ? account.right <= appearance.left && appearance.right <= about.left
                        && account.top === appearance.top && appearance.top === about.top
                    : account.bottom <= appearance.top && appearance.bottom <= about.top
                        && appearance.top - account.bottom < 24 && about.top - appearance.bottom < 24);
            }
            """, width > 896));

        var dashboardNav = page.GetByRole(AriaRole.Navigation, new() { Name = "Dashboard navigation" });
        if (width <= 896)
            await page.Locator(".pane-list-toggle").ClickAsync();
        await Expect(dashboardNav.GetByRole(AriaRole.Link, new() { Name = "Manage", Exact = true })).ToHaveCountAsync(0);
        await dashboardNav.GetByRole(AriaRole.Link, new() { Name = "Connections", Exact = true }).ClickAsync();
        await Expect(page).ToHaveURLAsync(connections);
        await Expect(revision).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard: Connections", Level = 1 })).ToBeAttachedAsync();
        await Expect(page.Locator("main").GetByRole(AriaRole.Heading, new() { Name = "Connections", Level = 2 })).ToBeVisibleAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));

        // Interactive navigation keeps the style the server rendered.
        if (width <= 896)
            await page.Locator(".pane-list-toggle").ClickAsync();
        await dashboardNav.GetByRole(AriaRole.Link, new() { Name = "Pages", Exact = true }).ClickAsync();
        await Expect(page).ToHaveURLAsync(pages);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard: Pages", Level = 1 })).ToBeAttachedAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));

        Assert.Contains($"data-design=\"{style}\"", await (await page.ReloadAsync())!.TextAsync());
        await page.WaitForDashboardNavigationReadyAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);

        // Another browser with no local state gets the owner's style in its first response.
        var elsewhere = await OpenAsync(browser, origin, Alice, viewport);
        Assert.Contains($"data-design=\"{style}\"", await (await elsewhere.GotoAsync(appearance))!.TextAsync());
        await elsewhere.WaitForDashboardNavigationReadyAsync();
        await Expect(elsewhere.GetByLabel("Design")).ToHaveValueAsync(style);

        // A different owner gets their own style, even with an experimental browser key from earlier work.
        var other = await OpenAsync(browser, origin, Bob, viewport, preseed: "localStorage.setItem('taylor-os.design', 'material')");
        Assert.Contains("data-design=\"fluent\"", await (await other.GotoAsync(appearance))!.TextAsync());
        await other.WaitForDashboardNavigationReadyAsync();
        await Expect(other.Locator("html")).ToHaveAttributeAsync("data-design", "fluent");
        await Expect(other.GetByLabel("Design")).ToHaveValueAsync("fluent");
        Assert.Null(designs.Saved(Bob));
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task ProfileThemeAndTimeZoneFollowTheOwnerToAnotherBrowserWithoutLegacyThemeLeakage(int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        await using var app = await StartAsync(designs);
        var origin = new Uri(app.Urls.Single());
        var settings = new Uri(origin, "/settings").AbsoluteUri;
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var viewport = new ViewportSize { Width = width, Height = 850 };
        const string legacyTheme = "localStorage.setItem('taylor-os.theme', 'violet')";
        var page = await OpenAsync(browser, origin, Alice, viewport, legacyTheme);
        await page.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Dark });
        await page.GotoAsync(settings);
        await page.WaitForDashboardNavigationReadyAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", "sage");
        await Expect(page.GetByLabel("Display time zone")).ToHaveValueAsync("");

        // Act
        await page.GetByLabel("Theme", new() { Exact = true }).SelectOptionAsync("system");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", "system");
        var zonePicker = page.GetByLabel("Display time zone");
        await Expect(zonePicker).ToBeVisibleAsync();
        await zonePicker.SelectOptionAsync("Pacific/Auckland");
        await Expect(page.GetByLabel("Display time zone")).ToHaveValueAsync("Pacific/Auckland");

        // Assert
        var elsewhere = await OpenAsync(browser, origin, Alice, viewport, legacyTheme);
        await elsewhere.EmulateMediaAsync(new() { ColorScheme = ColorScheme.Light });
        Assert.Contains("data-theme=\"system\"", await (await elsewhere.GotoAsync(settings))!.TextAsync());
        await elsewhere.WaitForDashboardNavigationReadyAsync();
        await Expect(elsewhere.GetByLabel("Theme", new() { Exact = true })).ToHaveValueAsync("system");
        await Expect(elsewhere.GetByLabel("Display time zone")).ToHaveValueAsync("Pacific/Auckland");
        Assert.NotEqual(await page.Locator("body").EvaluateAsync<string>("body => getComputedStyle(body).backgroundColor"),
            await elsewhere.Locator("body").EvaluateAsync<string>("body => getComputedStyle(body).backgroundColor"));
        await Expect(page.GetByLabel("Theme", new() { Exact = true })).ToHaveValueAsync("system");

        // Switch profiles without clearing browser storage.
        await elsewhere.Context.AddCookiesAsync([new() { Name = FixtureAuthentication.Cookie, Value = Bob.ToString("D"), Url = origin.AbsoluteUri }]);
        await elsewhere.ReloadAsync();
        await Expect(elsewhere.Locator("html")).ToHaveAttributeAsync("data-theme", "sage");
        await Expect(elsewhere.GetByLabel("Display time zone")).ToHaveValueAsync("");

        await page.GetByLabel("Display time zone").SelectOptionAsync("");
        await Expect(page.GetByLabel("Display time zone")).ToHaveValueAsync("");
        await Expect(page.GetByLabel("Display time zone")).ToBeEnabledAsync();
        await page.ReloadAsync();
        await Expect(page.GetByLabel("Display time zone")).ToHaveValueAsync("");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", "system");
    }

    [BrowserTheory]
    [InlineData("fluent", false)]
    [InlineData("cupertino", true)]
    public async Task DesignKeepsFieldsAndNavigationTappableOnPhones(string style, bool keepsLargeFieldsOnDesktop)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        designs.Save(Alice, style);
        await using var app = await StartAsync(designs);
        var origin = new Uri(app.Urls.Single());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await OpenAsync(browser, origin, Alice, new() { Width = 390, Height = 850 });
        await page.GotoAsync(new Uri(origin, "/settings/appearance").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();

        var panel = page.Locator("main.tab-panel");
        await panel.EvaluateAsync("panel => { panel.appendChild(document.createElement('input')); }");
        var field = panel.GetByRole(AriaRole.Textbox);
        var brand = page.Locator(".masthead a.brand");
        // Act
        await page.Locator(".pane-list-toggle").ClickAsync();

        // Assert
        var destination = page.GetByRole(AriaRole.Navigation, new() { Name = "Dashboard navigation" }).GetByRole(AriaRole.Link, new() { Name = "Settings" });

        foreach (var target in new[] { field, page.GetByLabel("Design"), brand, destination })
        {
            await Expect(target).ToBeVisibleAsync();
            Assert.True((await target.BoundingBoxAsync())!.Height >= 44);
        }

        await page.SetViewportSizeAsync(1280, 850);
        Assert.Equal(keepsLargeFieldsOnDesktop, (await field.BoundingBoxAsync())!.Height >= 44);
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task UnknownSavedStyleRendersFluentFromTheFirstResponse(int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        designs.Save(Alice, "taylor");
        await using var app = await StartAsync(designs);
        var origin = new Uri(app.Urls.Single());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await OpenAsync(browser, origin, Alice, new() { Width = width, Height = 850 });

        // Act
        var response = await page.GotoAsync(new Uri(origin, "/settings/appearance").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        Assert.Contains("data-design=\"fluent\"", await response!.TextAsync());
        var design = page.GetByLabel("Design");
        await Expect(design).ToHaveValueAsync("fluent");
        Assert.Equal(["Fluent", "Material", "Cupertino"], await design.Locator("option").AllTextContentsAsync());
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        Assert.Equal("taylor", designs.Saved(Alice));

        // Signed-out pages have no attribute, and an unknown value matches no style rule; both get Fluent's tokens.
        var tokens = await page.EvaluateAsync<string[]>(
            """
            () => [undefined, "taylor", "fluent"].map(value => {
                const html = document.documentElement;
                if (value === undefined) html.removeAttribute("data-design"); else html.dataset.design = value;
                const style = getComputedStyle(html);
                return ["--radius-field", "--radius-nav", "--nav-selected-bg", "--button-bg", "--separator", "--focus-ring", "--font-body"]
                    .map(token => style.getPropertyValue(token)).join("|");
            })
            """);
        Assert.Single(tokens.Distinct());
    }

    [BrowserTheory]
    [InlineData("sage")]
    [InlineData("midnight")]
    public async Task EachStyleIsVisiblyDistinctAndKeepsTextReadable(string theme)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        await designs.DisplayFor(Alice).SetThemeAsync(theme, default);
        await using var app = await StartAsync(designs);
        var origin = new Uri(app.Urls.Single());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await OpenAsync(browser, origin, Alice, new() { Width = 1280, Height = 850 });
        await page.GotoAsync(new Uri(origin, "/settings/appearance").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();
        await page.Locator("main.tab-panel").EvaluateAsync(
            """
            panel => panel.insertAdjacentHTML("beforeend", `<div id="style-probe"><h2>Probe</h2>
                <button type="button" id="probe-secondary">Secondary</button>
                <button type="button" class="button-primary" id="probe-primary">Primary</button>
                <input id="probe-field" aria-label="Probe field" value="Text">
                <input id="probe-switch" type="checkbox" role="switch" aria-label="Probe switch"></div>`)
            """);
        var styles = new Dictionary<string, Dictionary<string, string>>();
        var contrast = new Dictionary<string, double[]>();

        // Act
        foreach (var style in new[] { "fluent", "material", "cupertino" })
        {
            await page.GetByLabel("Design").SelectOptionAsync(style);
            await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
            await page.Locator("#probe-field").FocusAsync();
            styles[style] = await page.EvaluateAsync<Dictionary<string, string>>(
                """
                () => {
                    const read = (selector, properties) => {
                        const style = getComputedStyle(document.querySelector(selector));
                        return properties.map(property => style.getPropertyValue(property)).join("|");
                    };
                    return {
                        navigation: read(".tab-button.active", ["background-color", "color", "border-top-left-radius", "box-shadow"]),
                        card: read(".settings-appearance", ["background-color", "border-top-color", "border-top-left-radius", "box-shadow"]),
                        lists: read("html", ["--separator", "--list-row-padding"]),
                        heading: read("#style-probe h2", ["font-size", "font-weight", "letter-spacing", "font-family"]),
                        secondary: read("#probe-secondary", ["background-color", "color", "border-top-color", "border-top-left-radius", "font-weight"]),
                        primary: read("#probe-primary", ["border-top-left-radius", "font-weight", "letter-spacing", "min-height"]),
                        destructive: read("html", ["--button-destructive-bg", "--button-destructive-border-color"]),
                        field: read("#probe-field", ["background-color", "border-top-color", "border-bottom-color", "border-bottom-left-radius", "outline-style", "outline-width", "outline-offset", "box-shadow"]),
                        switch: read("#probe-switch", ["width", "height", "background-color", "border-top-color"]),
                    };
                }
                """);
            contrast[style] = await page.EvaluateAsync<double[]>(
                """
                () => {
                    const channels = value => {
                        const numbers = value.match(/[\d.]+/g).map(Number);
                        return value.startsWith("color(") ? numbers.slice(0, 3) : numbers.slice(0, 3).map(n => n / 255);
                    };
                    const luminance = value => {
                        const [r, g, b] = channels(value).map(c => c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4);
                        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
                    };
                    const ratio = selector => {
                        const style = getComputedStyle(document.querySelector(selector));
                        const [a, b] = [luminance(style.color), luminance(style.backgroundColor)].sort((x, y) => y - x);
                        return (a + 0.05) / (b + 0.05);
                    };
                    return [".tab-button.active", "#probe-secondary", "#probe-primary", "#probe-field"].map(ratio);
                }
                """);
        }

        // Assert
        foreach (var part in styles["fluent"].Keys)
            Assert.True(styles.Values.Select(style => style[part]).Distinct().Count() == 3,
                $"The {part} looks the same in two styles: {string.Join(" / ", styles.Values.Select(style => style[part]))}");
        foreach (var (style, ratios) in contrast)
            Assert.True(ratios.All(ratio => ratio >= 4.5), $"{style} on {theme}: {string.Join(", ", ratios)}");
    }

    [BrowserTheory]
    [InlineData(1280)]
    public async Task FailedSaveKeepsTheSavedStyleAndSaysSo(int width)
    {
        // Arrange
        var designs = new FakeDesignStyles { FailNextSave = new TimeoutException() };
        await using var app = await StartAsync(designs);
        var origin = new Uri(app.Urls.Single());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await OpenAsync(browser, origin, Alice, new() { Width = width, Height = 850 });
        await page.GotoAsync(new Uri(origin, "/settings/appearance").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();

        var design = page.GetByLabel("Design");
        // Act
        await design.SelectOptionAsync("material");

        // Assert
        await Expect(page.GetByText("Your design style could not be saved. The previous style is still selected.")).ToBeVisibleAsync();
        await Expect(design).ToHaveValueAsync("fluent");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", "fluent");
        Assert.Null(designs.Saved(Alice));
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task BriefDisconnectRejoinsTheExistingCircuit(int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        await using var app = await StartAsync(designs);
        var origin = new Uri(app.Urls.Single());
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await OpenAsync(browser, origin, Alice, new() { Width = width, Height = 850 });
        var socket = new TaskCompletionSource<IWebSocketRoute>(TaskCreationOptions.RunContinuationsAsynchronously);
        await RouteCircuitsAsync(page, socket);
        await page.GotoAsync(new Uri(origin, "/settings/appearance").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();
        await page.EvaluateAsync("window.recoveryTestMarker = true");

        // Act
        await (await socket.Task.WaitAsync(TimeSpan.FromSeconds(10))).CloseAsync(new() { Code = 1011 });

        // Assert
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Dashboard connection" });
        await Expect(dialog).ToBeVisibleAsync();
        await Expect(dialog).ToBeHiddenAsync();

        Assert.True(await page.EvaluateAsync<bool>("window.recoveryTestMarker === true"));
        await page.GetByLabel("Design").SelectOptionAsync("fluent");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", "fluent");
    }

    [BrowserTheory]
    [InlineData(390, 1280)]
    public async Task RestartRecoversInTheVisibleTabAfterStaleSessionNegotiation(int phoneWidth, int desktopWidth)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        await using var app = await StartAsync(designs);
        var origin = new Uri(app.Urls.Single());
        var address = new Uri(origin, "/settings/appearance?source=recovery#design").AbsoluteUri;
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await OpenAsync(browser, origin, Alice, new() { Width = phoneWidth, Height = 850 });
        var socket = new TaskCompletionSource<IWebSocketRoute>(TaskCreationOptions.RunContinuationsAsynchronously);
        await RouteCircuitsAsync(page, socket);
        var down = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var navigated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attemptsWhileDown = new ConcurrentQueue<long>();
        await page.RouteAsync("**/_blazor/negotiate?**", route =>
        {
            if (!down.Task.IsCompleted || navigated.Task.IsCompleted)
                return route.ContinueAsync();
            if (ready.Task.IsCompleted)
                return route.FulfillAsync(new() { Status = 401 });

            attemptsWhileDown.Enqueue(Stopwatch.GetTimestamp());
            return route.FulfillAsync(new() { Status = 503, Body = "no available server" });
        });
        await page.RouteAsync("**/health", route => route.FulfillAsync(ready.Task.IsCompleted
            ? new() { Status = 200, Body = "Healthy" }
            : new() { Status = 503, Body = "Unhealthy" }));
        await page.GotoAsync(address);
        await page.WaitForDashboardNavigationReadyAsync();
        await page.EvaluateAsync("""
            () => {
                window.recoveryVisibilityChanges = 0;
                document.addEventListener("visibilitychange", () => window.recoveryVisibilityChanges++);
            }
            """);
        var navigationCount = 0;
        page.Request += (_, request) =>
        {
            if (request.IsNavigationRequest && request.Frame == page.MainFrame)
            {
                Interlocked.Increment(ref navigationCount);
                navigated.TrySetResult();
            }
        };

        // Act
        down.SetResult();
        var unavailable = page.WaitForResponseAsync(response => response.Url.EndsWith("/health", StringComparison.Ordinal) && response.Status == 503);
        await (await socket.Task.WaitAsync(TimeSpan.FromSeconds(10))).CloseAsync(new() { Code = 1011 });
        await unavailable;

        // Assert
        var attempts = attemptsWhileDown.ToArray();
        Assert.Equal(3, attempts.Length);
        for (var i = 1; i < attempts.Length; i++)
            Assert.True(Stopwatch.GetElapsedTime(attempts[i - 1], attempts[i]) >= TimeSpan.FromSeconds(2));
        Assert.Equal(0, Volatile.Read(ref navigationCount));
        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Dashboard connection" });
        await Expect(dialog.GetByText("You may need to sign in again", new() { Exact = false })).ToBeVisibleAsync();
        foreach (var style in new[] { "material", "fluent", "cupertino" })
        {
            await page.Locator("html").EvaluateAsync("(html, style) => html.dataset.design = style", style);
            foreach (var width in new[] { phoneWidth, desktopWidth })
            {
                await page.SetViewportSizeAsync(width, 850);
                await Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Retry" })).ToBeInViewportAsync();
                var bounds = (await dialog.BoundingBoxAsync())!;
                Assert.True(bounds.X >= 0 && bounds.X + bounds.Width <= width);
            }
        }

        Assert.Equal(0, await page.EvaluateAsync<int>("window.recoveryVisibilityChanges"));
        var stale = page.WaitForResponseAsync(response => response.Url.Contains("/_blazor/negotiate?", StringComparison.Ordinal) && response.Status == 401);
        var reload = page.WaitForResponseAsync(response => response.Request.IsNavigationRequest && response.Request.Frame == page.MainFrame);
        ready.SetResult();
        await stale;
        Assert.Equal(200, (await reload).Status);
        await page.WaitForDashboardNavigationReadyAsync();

        Assert.Equal(address, page.Url);
        Assert.Equal(1, Volatile.Read(ref navigationCount));
        await Expect(dialog).ToBeHiddenAsync();
        await page.GetByLabel("Design").SelectOptionAsync("cupertino");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", "cupertino");
    }

    private static Task RouteCircuitsAsync(IPage page, TaskCompletionSource<IWebSocketRoute> connected) =>
        page.RouteWebSocketAsync("**/_blazor?**", route =>
        {
            route.ConnectToServer();
            connected.TrySetResult(route);
        });

    private static async Task<IPage> OpenAsync(IBrowser browser, Uri origin, Guid owner, ViewportSize viewport, string? preseed = null)
    {
        var context = await browser.NewContextAsync(new() { ViewportSize = viewport });
        await context.ServeSubresourcesAsync(origin);
        await context.AddCookiesAsync([new() { Name = FixtureAuthentication.Cookie, Value = owner.ToString("D"), Url = origin.AbsoluteUri }]);
        if (preseed is not null)
            await context.AddInitScriptAsync(preseed);
        return await context.NewPageAsync();
    }

    private static async Task<WebApplication> StartAsync(FakeDesignStyles designs, IUserAgents? agents = null, bool showSki = false,
        ICopilotSessionsPaneSource? sessions = null)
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
        builder.Services.AddPaneNotifications().AddPaneView<SettingsPaneView>()
            .AddSingleton(new SettingsBuildInfo(FixtureRevision))
            .AddPaneView<TayOs.Components.Panes.Settings.ConnectionsPaneView>().AddPaneView<PagesPaneView>()
            .AddScoped<ConnectionGroups>();
        if (agents is not null)
        {
            builder.Services.AddPaneView<AgentsPaneView>();
        }
        if (showSki)
            builder.Services.AddBrowserLocalePreferences().AddPaneView<SkiPaneView>().AddSingleton<ISkiResortCardRegion, AvalancheDangerRegion>();
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(Arg.Any<ChangeTopic>()).Returns(NullChangeToken.Singleton);
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        builder.Services.AddSingleton(changes).AddSingleton(failures).AddSingleton(TimeProvider.System)
            .AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>()
            .AddSingleton<TayOsUsers>(new Users(designs, agents, showSki, sessions));

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            if (OwnerIdentity.GetTayOsUser(context.User) is { } owner)
                context.Features.Set<ITayOsUser>(await context.RequestServices.GetRequiredService<TayOsUsers>().OpenAsync(owner));
            await next(context);
        });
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

    private sealed class Users(FakeDesignStyles designs, IUserAgents? agents, bool showSki, ICopilotSessionsPaneSource? sessions)
        : TayOsUsers
    {
        public override ValueTask<IOpenTayOsUser> OpenAsync(TayOsUser owner, CancellationToken ct = default)
        {
            var user = TestUsers.Features(owner.Id);
            user.Features.Set(designs.For(owner.Id));
            user.Features.Set(designs.DisplayFor(owner.Id));
            user.Features.Set(designs.Changes(owner.Id));
            user.Features.Set(Substitute.For<IAgentOrchestratorService>());
            user.Features.Set(Substitute.For<IJobLogReader>());
            if (agents is not null)
            {
                user.Features.Set(agents);
                user.Features.Set(OwnerAgentWork.Instance);
            }
            if (sessions is not null)
            {
                user.Features.Set(sessions);
                user.Features.Set(OwnerCopilotSessions.Instance);
            }
            if (showSki)
            {
                var now = TimeProvider.System.GetUtcNow();
                var forecast = Substitute.For<IAvalancheDangerFeature>();
                forecast.ReadAsync(Arg.Any<CancellationToken>()).Returns(new AvalancheDanger[]
                {
                    new("Summit Zone", "Fixture Avalanche Center", AvalancheDangerLevel.Considerable,
                        now.AddHours(-2), now.AddHours(2), null, new("https://forecast.example/forecasts/#/summit"),
                        new("Fixture Service", new("https://forecast.example/")))
                });
                var resort = Substitute.For<ISkiResort>();
                resort.Id.Returns(1);
                resort.Name.Returns("Fixture Ski Resort");
                resort.Features.Returns(new FeatureCollection());
                resort.Features.AddKeyed("fixture", forecast);
                user.Features.AddKeyed("1", resort);
                var ski = Substitute.For<ISkiPaneInputs>();
                ski.ListAsync(Arg.Any<CancellationToken>()).Returns(new ISkiResort[] { resort });
                ski.ReloadTopics.Returns(Array.Empty<ChangeTopic>());
                user.Features.Set(ski);
            }
            return ValueTask.FromResult<IOpenTayOsUser>(new Opened(user));
        }
    }

    private sealed class Opened(ITayOsUser user) : IOpenTayOsUser
    {
        public Guid Id => user.Id;
        public IFeatureCollection Features => user.Features;
        public IChangeToken ChangeToken => user.ChangeToken;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private const string FixtureRevision = "0123456789abcdef0123456789abcdef0123456789ABCDEF0123456789ABCDEF";

    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Cookie = "fixture-owner";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(Request.Cookies[Cookie] is { } owner
                ? AuthenticateResult.Success(new AuthenticationTicket(
                    new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner)], Scheme.Name)), Scheme.Name))
                : AuthenticateResult.NoResult());
    }
}
