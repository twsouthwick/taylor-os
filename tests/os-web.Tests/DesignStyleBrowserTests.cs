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
public sealed class DesignStyleBrowserTests(ChromiumFixture chromium, DesignStyleBrowserTests.Host host)
    : IClassFixture<ChromiumFixture>, IClassFixture<DesignStyleBrowserTests.Host>, IAsyncLifetime
{
    private readonly Guid Alice = Guid.NewGuid();
    private readonly Guid Bob = Guid.NewGuid();
    private readonly List<IBrowserContext> _contexts = [];

    public static TheoryData<string, int> AgentLayouts
    {
        get
        {
            var data = new TheoryData<string, int>();
            foreach (var style in new[] { "material", "fluent", "cupertino" })
            {
                foreach (var width in new[] { 375, 768, 1280, 1920 })
                    data.Add(style, width);
            }
            return data;
        }
    }

    /// <summary>Each style at a tablet width, plus the narrowest and widest agent layouts for one style.</summary>
    public static TheoryData<string, int> AgentBehaviors => new()
    {
        { "material", 768 }, { "fluent", 768 }, { "cupertino", 768 }, { "cupertino", 375 }, { "cupertino", 1920 },
    };

    public static TheoryData<string, int> SettingsLayouts => new()
    {
        { "material", 390 }, { "material", 1280 }, { "fluent", 390 }, { "fluent", 1280 }, { "cupertino", 390 }, { "cupertino", 1280 },
    };

    /// <summary>Each style at a desktop width, plus the phone width for one style.</summary>
    public static TheoryData<string, int> SettingsBehaviors => new()
    {
        { "material", 1280 }, { "fluent", 1280 }, { "cupertino", 1280 }, { "cupertino", 390 },
    };

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var context in _contexts)
            await context.DisposeAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(AgentLayouts))]
    public async Task AgentsActivityFitsWithTappableSectionsAndFilters(string style, int width)
    {
        // Arrange
        var page = await OpenActivityAsync(style, width);

        // Act
        await page.GotoAsync(Url("/agents"));
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        var sections = AgentsSections(page);
        var activity = Section(sections, "Activity");
        var summary = page.GetByRole(AriaRole.Group, new() { Name = "Activity summary" });
        var filter = page.GetByRole(AriaRole.Group, new() { Name = "Show" });
        var rows = page.Locator(".activity-row");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(sections.GetByRole(AriaRole.Button)).ToHaveTextAsync(["Activity", "My agents", "Schedules"]);
        await Expect(activity).ToHaveAttributeAsync("aria-current", "page");
        await Expect(rows).ToHaveCountAsync(3);
        await Expect(rows.Locator(".activity-row__kind")).ToHaveTextAsync(["Run", "Session", "Run"]);
        await Expect(filter.GetByRole(AriaRole.Button)).ToHaveTextAsync(["All activity", "Runs", "Sessions"]);
        var targets = new[] { activity, Section(sections, "My agents"), Section(sections, "Schedules") }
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
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task TheNeedsAttentionSummaryFiltersActivityFromTheKeyboard(string style, int width)
    {
        // Arrange
        var page = await OpenActivityAsync(style, width, "/agents");
        var attention = NeedsAttention(page);
        await attention.FocusAsync();

        // Act
        await page.Keyboard.PressAsync("Enter");

        // Assert
        await Expect(attention).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(page.Locator(".activity-row")).ToHaveCountAsync(1);
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task ClearingTheSummaryFilterShowsAllActivityAgain(string style, int width)
    {
        // Arrange
        var page = await OpenActivityAsync(style, width, "/agents");
        var rows = page.Locator(".activity-row");
        await NeedsAttention(page).PressAsync("Enter");
        await rows.Nth(1).WaitForAsync(new() { State = WaitForSelectorState.Detached });

        // Act
        await page.GetByRole(AriaRole.Group, new() { Name = "Activity summary" })
            .GetByRole(AriaRole.Button, new() { Name = "Clear filter: Needs attention" }).ClickAsync();

        // Assert
        await Expect(rows).ToHaveCountAsync(3);
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task TabAndEnterOpenMyAgentsFromActivity(string style, int width)
    {
        // Arrange
        var page = await OpenActivityAsync(style, width, "/agents");
        var myAgents = Section(AgentsSections(page), "My agents");
        await Section(AgentsSections(page), "Activity").FocusAsync();

        // Act
        await page.Keyboard.PressAsync("Tab");
        var focused = await IsFocusedAsync(myAgents);
        await page.Keyboard.PressAsync("Enter");

        // Assert
        Assert.True(focused);
        await Expect(myAgents).ToHaveAttributeAsync("aria-current", "page");
        await Expect(page.Locator("section[aria-label='My agents']")).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task TabAndSpaceOpenSchedulesFromMyAgents(string style, int width)
    {
        // Arrange
        var page = await OpenActivityAsync(style, width, "/agents");
        var myAgents = Section(AgentsSections(page), "My agents");
        var schedules = Section(AgentsSections(page), "Schedules");
        await myAgents.PressAsync("Enter");
        await page.Locator("section[aria-label='My agents']").WaitForAsync();
        await myAgents.FocusAsync();

        // Act
        await page.Keyboard.PressAsync("Tab");
        var focused = await IsFocusedAsync(schedules);
        await page.Keyboard.PressAsync("Space");

        // Assert
        Assert.True(focused);
        await Expect(schedules).ToHaveAttributeAsync("aria-current", "page");
        await Expect(page.Locator("section[aria-label='Schedules']")).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task RemovingABuiltInAgentSaysItsSchedulesKeepRunning(string style, int width)
    {
        // Arrange
        var (page, _) = await OpenMyAgentsAsync(style, width);
        await BuiltInAgent(page).PressAsync("Enter");

        // Act
        await page.GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true }).PressAsync("Enter");

        // Assert
        await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Built-in agent details" }))
            .ToContainTextAsync("Any active schedules will keep running");
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task ConfirmingRemovalTakesTheBuiltInAgentOffMyAgents(string style, int width)
    {
        // Arrange
        var (page, _) = await OpenMyAgentsAsync(style, width);
        await BuiltInAgent(page).PressAsync("Enter");
        await page.GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true }).PressAsync("Enter");

        // Act
        await page.GetByRole(AriaRole.Button, new() { Name = "Confirm removal" }).PressAsync("Enter");

        // Assert
        await Expect(BuiltInAgent(page)).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [MemberData(nameof(AgentLayouts))]
    public async Task ARemovedBuiltInAgentIsOfferedAsATemplateThatFits(string style, int width)
    {
        // Arrange
        var (page, _) = await OpenMyAgentsAsync(style, width);
        await RemoveBuiltInAgentAsync(page);

        // Act
        await page.GetByRole(AriaRole.Button, new() { Name = "New agent", Exact = true }).PressAsync("Enter");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start from a template" }).PressAsync("Enter");

        // Assert
        var templates = Templates(page);
        await Expect(templates).ToContainTextAsync("Removed from My agents");
        Assert.True(await templates.EvaluateAsync<bool>("""
            list => list.scrollWidth <= list.clientWidth + 1 &&
                list.getBoundingClientRect().right <= innerWidth + 1 &&
                document.documentElement.scrollWidth <= innerWidth
            """));
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task AddingBackARemovedBuiltInAgentSelectsIt(string style, int width)
    {
        // Arrange
        var (page, _) = await OpenMyAgentsAsync(style, width);
        await RemoveBuiltInAgentAsync(page);
        await page.GetByRole(AriaRole.Button, new() { Name = "New agent", Exact = true }).PressAsync("Enter");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start from a template" }).PressAsync("Enter");

        // Act
        await Templates(page).GetByRole(AriaRole.Button, new() { Name = "Add back Fixture morning briefing (version 1)" }).PressAsync("Enter");

        // Assert
        await Expect(BuiltInAgent(page)).ToHaveAttributeAsync("aria-current", "true");
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task ANewAgentStacksItsRowsAndFocusesTheName(string style, int width)
    {
        // Arrange
        var (page, _) = await OpenMyAgentsAsync(style, width);

        // Act
        await page.GetByRole(AriaRole.Button, new() { Name = "New agent", Exact = true }).ClickAsync();

        // Assert
        await Expect(page.Locator(".agent-editor .agent-editor-row h4")).ToHaveTextAsync(["Instructions", "Tools & sources"]);
        await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Agent name" })).ToBeFocusedAsync();
        await Expect(AddTool(page)).ToBeDisabledAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task AddingAToolWithSourceChoicesFocusesItsSourcePicker(string style, int width)
    {
        // Arrange
        var (page, _) = await OpenNewAgentAsync(style, width);

        // Act
        await ToolPicker(page).SelectOptionAsync("fixture.feed");
        await AddTool(page).ClickAsync();

        // Assert
        await Expect(FeedSource(page)).ToBeFocusedAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task AddingAToolWithAFreeTextSourceFocusesItsField(string style, int width)
    {
        // Arrange
        var (page, _) = await OpenNewAgentAsync(style, width);
        await ToolPicker(page).SelectOptionAsync("fixture.feed");
        await AddTool(page).ClickAsync();
        await FeedSource(page).SelectOptionAsync("feed-2");

        // Act
        await ToolPicker(page).SelectOptionAsync("fixture.notes");
        await AddTool(page).ClickAsync();

        // Assert
        await Expect(NotesSource(page)).ToBeFocusedAsync();
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task RequiringASourceCountsTheSelectedSources(string style, int width)
    {
        // Arrange
        var (page, _) = await OpenNewAgentAsync(style, width);
        await AddFeedAndNotesToolsAsync(page);

        // Act
        await RequireNotesSource(page).CheckAsync();

        // Assert
        await Expect(page.Locator("[data-state='agent-editor-summary']")).ToContainTextAsync("1 source selected.");
    }

    [BrowserTheory]
    [MemberData(nameof(AgentLayouts))]
    public async Task SavingAnAgentWithoutANameAsksForOneAndSavesNothing(string style, int width)
    {
        // Arrange
        var (page, agents) = await OpenNewAgentAsync(style, width);
        await AddFeedAndNotesToolsAsync(page);
        await RequireNotesSource(page).CheckAsync();

        // Act
        await page.GetByRole(AriaRole.Button, new() { Name = "Save agent", Exact = true }).ClickAsync();

        // Assert
        await Expect(page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Enter an agent name.");
        await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Agent name" })).ToBeFocusedAsync();
        await agents.PrivateAgents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
        var editor = page.Locator(".agent-editor");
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
    }

    [BrowserTheory]
    [MemberData(nameof(AgentBehaviors))]
    public async Task RemovingAToolReturnsFocusToTheToolPicker(string style, int width)
    {
        // Arrange
        var (page, _) = await OpenNewAgentAsync(style, width);
        await AddFeedAndNotesToolsAsync(page);

        // Act
        await page.Locator("[data-tool-id='fixture.feed']").GetByRole(AriaRole.Button, new() { Name = "Remove Fixture feed reader" }).ClickAsync();

        // Assert
        await Expect(ToolPicker(page)).ToBeFocusedAsync();
    }

    [BrowserTheory]
    [InlineData("material", 390)]
    [InlineData("material", 1440)]
    [InlineData("fluent", 390)]
    [InlineData("fluent", 1440)]
    [InlineData("cupertino", 390)]
    [InlineData("cupertino", 1440)]
    public async Task RunTreeFitsAndOpensTheSelectedNode(string style, int width)
    {
        // Arrange
        var (page, run) = await OpenRunTreeAsync(style, width);

        // Act
        await page.GotoAsync(Url($"/agents/runs/{run:D}/nodes/5"));
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        var selected = SelectedRunNode(page);
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(selected).ToContainTextAsync("Research");
        await Expect(selected).ToHaveAttributeAsync("aria-level", "6");
        await Expect(RunExcerpt(page)).ToBeVisibleAsync();
        Assert.True(await selected.Locator(":scope > .agent-tree__node").EvaluateAsync<bool>("""
            node => node.getBoundingClientRect().left >= 0 &&
                node.getBoundingClientRect().right <= innerWidth + 1 &&
                node.scrollWidth <= node.clientWidth + 1
            """));
    }

    [BrowserTheory]
    [InlineData("material", 1440)]
    [InlineData("fluent", 1440)]
    [InlineData("cupertino", 1440)]
    [InlineData("cupertino", 390)]
    public async Task ReloadingARunNodeAddressRestoresTheSelectedNode(string style, int width)
    {
        // Arrange
        var (page, run) = await OpenRunTreeAsync(style, width);
        await page.GotoAsync(Url($"/agents/runs/{run:D}/nodes/5"));
        await page.WaitForDashboardNavigationReadyAsync();

        // Act
        await page.ReloadAsync();
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        await Expect(SelectedRunNode(page)).ToContainTextAsync("Research");
        await Expect(RunExcerpt(page)).ToBeVisibleAsync();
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
        host.Use(designs, showSki: true);
        var page = await OpenAsync(Alice, new() { Width = width, Height = 850 });

        // Act
        await page.GotoAsync(Url("/ski"));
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
    [MemberData(nameof(SettingsBehaviors))]
    public async Task TheFirstResponseRendersTheOwnersSavedDesign(string style, int width)
    {
        // Arrange
        var page = await OpenSettingsAsync(style, width, saved: style);

        // Act
        var response = await page.GotoAsync(Url("/settings"));
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        Assert.Contains($"data-design=\"{style}\"", await response!.TextAsync());
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Account" })).ToBeVisibleAsync();
        await Expect(page.GetByLabel("Design")).ToHaveValueAsync(style);
    }

    [BrowserTheory]
    [MemberData(nameof(SettingsBehaviors))]
    public async Task SettingsShowsTheShortRevisionAndCopiesTheFullOne(string style, int width)
    {
        // Arrange
        var page = await OpenSettingsAsync(style, width, saved: style, path: "/settings");
        await page.Context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);

        // Act
        await page.GetByRole(AriaRole.Button, new() { Name = "Copy full revision" }).PressAsync("Enter");

        // Assert
        await Expect(page.Locator(".settings-revision code")).ToHaveTextAsync(FixtureRevision[..12]);
        await Expect(page.GetByRole(AriaRole.Status).Filter(new() { HasText = "Revision copied." })).ToBeVisibleAsync();
        Assert.Equal(FixtureRevision, await page.EvaluateAsync<string>("navigator.clipboard.readText()"));
    }

    [BrowserTheory]
    [InlineData("material", 390, "4px")]
    [InlineData("material", 1280, "4px")]
    [InlineData("fluent", 390, "4px")]
    [InlineData("fluent", 1280, "4px")]
    [InlineData("cupertino", 390, "10px")]
    [InlineData("cupertino", 1280, "10px")]
    public async Task ChoosingADesignAppliesAndSavesItForTheOwnerWithoutBrowserStorage(string style, int width, string fieldRadius)
    {
        // Arrange
        var page = await OpenSettingsAsync(style, width, saved: Other(style), path: "/settings");
        var design = page.GetByLabel("Design");

        // Act
        await design.SelectOptionAsync(style);

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        Assert.Equal(style, host.Scenario.Designs.Saved(Alice));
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
    }

    [BrowserTheory]
    [MemberData(nameof(SettingsLayouts))]
    public async Task TheNavigationHasNoManageEntryAndOpensConnectionsThatFit(string style, int width)
    {
        // Arrange
        var page = await OpenSettingsAsync(style, width, saved: style, path: "/settings");
        var navigation = DashboardNavigation(page);
        if (width <= 896)
            await page.Locator(".pane-list-toggle").ClickAsync();

        // Act
        await navigation.GetByRole(AriaRole.Link, new() { Name = "Connections", Exact = true }).ClickAsync();

        // Assert
        await Expect(navigation.GetByRole(AriaRole.Link, new() { Name = "Manage", Exact = true })).ToHaveCountAsync(0);
        await Expect(page).ToHaveURLAsync(Url("/connections"));
        await Expect(page.Locator(".settings-revision code")).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard: Connections", Level = 1 })).ToBeAttachedAsync();
        await Expect(page.Locator("main").GetByRole(AriaRole.Heading, new() { Name = "Connections", Level = 2 })).ToBeVisibleAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));
    }

    [BrowserTheory]
    [MemberData(nameof(SettingsLayouts))]
    public async Task InteractiveNavigationKeepsAChosenDesign(string style, int width)
    {
        // Arrange
        var page = await ChooseDesignAsync(style, width);
        if (width <= 896)
            await page.Locator(".pane-list-toggle").ClickAsync();

        // Act
        await DashboardNavigation(page).GetByRole(AriaRole.Link, new() { Name = "Pages", Exact = true }).ClickAsync();

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/pages"));
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard: Pages", Level = 1 })).ToBeAttachedAsync();
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));
    }

    [BrowserTheory]
    [MemberData(nameof(SettingsBehaviors))]
    public async Task AReloadRendersAChosenDesignInTheFirstResponse(string style, int width)
    {
        // Arrange
        var page = await ChooseDesignAsync(style, width);

        // Act
        var response = await page.ReloadAsync();
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        Assert.Contains($"data-design=\"{style}\"", await response!.TextAsync());
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
    }

    [BrowserTheory]
    [MemberData(nameof(SettingsBehaviors))]
    public async Task AnotherBrowserWithNoLocalStateGetsAChosenDesignInItsFirstResponse(string style, int width)
    {
        // Arrange
        await ChooseDesignAsync(style, width);
        var elsewhere = await OpenAsync(Alice, new() { Width = width, Height = 850 });

        // Act
        var response = await elsewhere.GotoAsync(Url("/settings/appearance"));
        await elsewhere.WaitForDashboardNavigationReadyAsync();

        // Assert
        Assert.Contains($"data-design=\"{style}\"", await response!.TextAsync());
        await Expect(elsewhere.GetByLabel("Design")).ToHaveValueAsync(style);
    }

    [BrowserTheory]
    [MemberData(nameof(SettingsBehaviors))]
    public async Task AnotherOwnerGetsTheirOwnDesignEvenWithAnEarlierBrowserKey(string style, int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        designs.Save(Alice, style);
        host.Use(designs);
        var other = await OpenAsync(Bob, new() { Width = width, Height = 850 }, preseed: "localStorage.setItem('taylor-os.design', 'material')");

        // Act
        var response = await other.GotoAsync(Url("/settings/appearance"));
        await other.WaitForDashboardNavigationReadyAsync();

        // Assert
        Assert.Contains("data-design=\"fluent\"", await response!.TextAsync());
        await Expect(other.Locator("html")).ToHaveAttributeAsync("data-design", "fluent");
        await Expect(other.GetByLabel("Design")).ToHaveValueAsync("fluent");
        Assert.Null(designs.Saved(Bob));
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task ANewOwnerGetsTheDefaultThemeAndNoTimeZoneDespiteALegacyBrowserTheme(int width)
    {
        // Arrange
        host.Use(new FakeDesignStyles());
        var page = await OpenProfileAsync(Alice, width, ColorScheme.Dark);

        // Act
        await page.GotoAsync(Url("/settings"));
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", "sage");
        await Expect(page.GetByLabel("Display time zone")).ToHaveValueAsync("");
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task ChoosingTheSystemThemeAppliesIt(int width)
    {
        // Arrange
        host.Use(new FakeDesignStyles());
        var page = await OpenProfileAsync(Alice, width, ColorScheme.Dark, "/settings");

        // Act
        await page.GetByLabel("Theme", new() { Exact = true }).SelectOptionAsync("system");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", "system");
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task ChoosingADisplayTimeZoneShowsIt(int width)
    {
        // Arrange
        host.Use(new FakeDesignStyles());
        var page = await OpenProfileAsync(Alice, width, ColorScheme.Dark, "/settings");
        var zonePicker = page.GetByLabel("Display time zone");
        await zonePicker.WaitForAsync();

        // Act
        await zonePicker.SelectOptionAsync("Pacific/Auckland");

        // Assert
        await Expect(page.GetByLabel("Display time zone")).ToHaveValueAsync("Pacific/Auckland");
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task ProfileThemeAndTimeZoneFollowTheOwnerToAnotherBrowserWithoutLegacyThemeLeakage(int width)
    {
        // Arrange
        host.Use(new FakeDesignStyles());
        var page = await OpenProfileAsync(Alice, width, ColorScheme.Dark, "/settings");
        await page.GetByLabel("Theme", new() { Exact = true }).SelectOptionAsync("system");
        await page.WaitForSelectorAsync("html[data-theme=system]", new() { State = WaitForSelectorState.Attached });
        await page.GetByLabel("Display time zone").SelectOptionAsync("Pacific/Auckland");
        await page.WaitForFunctionAsync("element => element.value === 'Pacific/Auckland'",
            await page.GetByLabel("Display time zone").ElementHandleAsync());
        var elsewhere = await OpenProfileAsync(Alice, width, ColorScheme.Light);

        // Act
        var response = await elsewhere.GotoAsync(Url("/settings"));
        await elsewhere.WaitForDashboardNavigationReadyAsync();

        // Assert
        Assert.Contains("data-theme=\"system\"", await response!.TextAsync());
        await Expect(elsewhere.GetByLabel("Theme", new() { Exact = true })).ToHaveValueAsync("system");
        await Expect(elsewhere.GetByLabel("Display time zone")).ToHaveValueAsync("Pacific/Auckland");
        Assert.NotEqual(await page.Locator("body").EvaluateAsync<string>("body => getComputedStyle(body).backgroundColor"),
            await elsewhere.Locator("body").EvaluateAsync<string>("body => getComputedStyle(body).backgroundColor"));
        await Expect(page.GetByLabel("Theme", new() { Exact = true })).ToHaveValueAsync("system");
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task SwitchingProfilesInABrowserShowsTheOtherOwnersThemeAndTimeZone(int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        await designs.DisplayFor(Alice).SetThemeAsync("system", default);
        await designs.DisplayFor(Alice).SetTimeZoneAsync("Pacific/Auckland", default);
        host.Use(designs);
        var page = await OpenProfileAsync(Alice, width, ColorScheme.Light, "/settings");

        // Act
        // Switch profiles without clearing browser storage.
        await page.Context.AddCookiesAsync([new() { Name = FixtureAuthentication.Cookie, Value = Bob.ToString("D"), Url = host.Origin.AbsoluteUri }]);
        await page.ReloadAsync();

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", "sage");
        await Expect(page.GetByLabel("Display time zone")).ToHaveValueAsync("");
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task ClearingTheDisplayTimeZoneShowsNoZoneAndKeepsThePickerEnabled(int width)
    {
        // Arrange
        var page = await OpenWithTimeZoneAsync(width);

        // Act
        await page.GetByLabel("Display time zone").SelectOptionAsync("");

        // Assert
        await Expect(page.GetByLabel("Display time zone")).ToHaveValueAsync("");
        await Expect(page.GetByLabel("Display time zone")).ToBeEnabledAsync();
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task AClearedDisplayTimeZoneStaysClearedAfterAReload(int width)
    {
        // Arrange
        var page = await OpenWithTimeZoneAsync(width);
        var zone = page.GetByLabel("Display time zone");
        await zone.SelectOptionAsync("");
        await page.WaitForFunctionAsync("element => element.value === '' && !element.disabled", await zone.ElementHandleAsync());

        // Act
        await page.ReloadAsync();

        // Assert
        await Expect(page.GetByLabel("Display time zone")).ToHaveValueAsync("");
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-theme", "system");
    }

    [BrowserTheory]
    [InlineData("fluent")]
    [InlineData("cupertino")]
    public async Task DesignKeepsFieldsAndNavigationTappableOnPhones(string style)
    {
        // Arrange
        var page = await OpenPhoneAppearanceWithFieldAsync(style);
        var field = page.Locator("main.tab-panel").GetByRole(AriaRole.Textbox);
        var brand = page.Locator(".masthead a.brand");

        // Act
        await page.Locator(".pane-list-toggle").ClickAsync();

        // Assert
        var destination = DashboardNavigation(page).GetByRole(AriaRole.Link, new() { Name = "Settings" });
        foreach (var target in new[] { field, page.GetByLabel("Design"), brand, destination })
        {
            await Expect(target).ToBeVisibleAsync();
            Assert.True((await target.BoundingBoxAsync())!.Height >= 44);
        }
    }

    [BrowserTheory]
    [InlineData("fluent", false)]
    [InlineData("cupertino", true)]
    public async Task OnlyCupertinoKeepsLargeFieldsOnDesktops(string style, bool keepsLargeFieldsOnDesktop)
    {
        // Arrange
        var page = await OpenPhoneAppearanceWithFieldAsync(style);
        var field = page.Locator("main.tab-panel").GetByRole(AriaRole.Textbox);

        // Act
        await page.SetViewportSizeAsync(1280, 850);

        // Assert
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
        host.Use(designs);
        var page = await OpenAsync(Alice, new() { Width = width, Height = 850 });

        // Act
        var response = await page.GotoAsync(Url("/settings/appearance"));
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        Assert.Contains("data-design=\"fluent\"", await response!.TextAsync());
        var design = page.GetByLabel("Design");
        await Expect(design).ToHaveValueAsync("fluent");
        Assert.Equal(["Fluent", "Material", "Cupertino"], await design.Locator("option").AllTextContentsAsync());
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        Assert.Equal("taylor", designs.Saved(Alice));
    }

    [BrowserTheory]
    [InlineData(390)]
    [InlineData(1280)]
    public async Task SignedOutPagesAndUnknownStylesGetFluentsTokens(int width)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        designs.Save(Alice, "taylor");
        host.Use(designs);
        var page = await OpenAsync(Alice, new() { Width = width, Height = 850 });
        await page.GotoAsync(Url("/settings/appearance"));
        await page.WaitForDashboardNavigationReadyAsync();

        // Act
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

        // Assert
        Assert.Single(tokens.Distinct());
    }

    [BrowserTheory]
    [InlineData("sage")]
    [InlineData("midnight")]
    public async Task EachStyleIsVisiblyDistinct(string theme)
    {
        // Arrange
        var page = await OpenStyleProbeAsync(theme);
        var styles = new Dictionary<string, Dictionary<string, string>>();

        // Act
        foreach (var style in new[] { "fluent", "material", "cupertino" })
        {
            await ChooseProbeStyleAsync(page, style);
            styles[style] = await page.EvaluateAsync<Dictionary<string, string>>(ReadStyleParts);
        }

        // Assert
        foreach (var part in styles["fluent"].Keys)
            Assert.True(styles.Values.Select(style => style[part]).Distinct().Count() == 3,
                $"The {part} looks the same in two styles: {string.Join(" / ", styles.Values.Select(style => style[part]))}");
    }

    [BrowserTheory]
    [InlineData("sage", "fluent")]
    [InlineData("sage", "material")]
    [InlineData("sage", "cupertino")]
    [InlineData("midnight", "fluent")]
    [InlineData("midnight", "material")]
    [InlineData("midnight", "cupertino")]
    public async Task EachStyleKeepsTextReadable(string theme, string style)
    {
        // Arrange
        var page = await OpenStyleProbeAsync(theme);

        // Act
        await ChooseProbeStyleAsync(page, style);
        var ratios = await page.EvaluateAsync<double[]>(ReadContrast);

        // Assert
        Assert.True(ratios.All(ratio => ratio >= 4.5), $"{style} on {theme}: {string.Join(", ", ratios)}");
    }

    [BrowserTheory]
    [InlineData(1280)]
    public async Task FailedSaveKeepsTheSavedStyleAndSaysSo(int width)
    {
        // Arrange
        var designs = new FakeDesignStyles { FailNextSave = new TimeoutException() };
        host.Use(designs);
        var page = await OpenAsync(Alice, new() { Width = width, Height = 850 });
        await page.GotoAsync(Url("/settings/appearance"));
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
        var (page, socket) = await OpenRoutedAppearanceAsync(width);
        await page.EvaluateAsync("window.recoveryTestMarker = true");

        // Act
        await (await socket.WaitAsync(TimeSpan.FromSeconds(10))).CloseAsync(new() { Code = 1011 });

        // Assert
        var dialog = ConnectionDialog(page);
        await Expect(dialog).ToBeVisibleAsync();
        await Expect(dialog).ToBeHiddenAsync();
        Assert.True(await page.EvaluateAsync<bool>("window.recoveryTestMarker === true"));
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task ARejoinedCircuitStillAppliesDesignChanges(int width)
    {
        // Arrange
        var (page, socket) = await OpenRoutedAppearanceAsync(width);
        var dialog = ConnectionDialog(page);
        await (await socket.WaitAsync(TimeSpan.FromSeconds(10))).CloseAsync(new() { Code = 1011 });
        await dialog.WaitForAsync();
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Hidden });

        // Act
        await page.GetByLabel("Design").SelectOptionAsync("fluent");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", "fluent");
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task WhileTheServerIsDownReconnectionBacksOffWithoutReloading(int width)
    {
        // Arrange
        var recovery = await OpenRecoveryAsync(width);

        // Act
        await recovery.GoDownAsync();

        // Assert
        var attempts = recovery.AttemptsWhileDown.ToArray();
        Assert.Equal(3, attempts.Length);
        for (var i = 1; i < attempts.Length; i++)
            Assert.True(Stopwatch.GetElapsedTime(attempts[i - 1], attempts[i]) >= TimeSpan.FromSeconds(2));
        Assert.Equal(0, recovery.Navigations);
        await Expect(ConnectionDialog(recovery.Page).GetByText("You may need to sign in again", new() { Exact = false })).ToBeVisibleAsync();
    }

    [BrowserTheory]
    [InlineData("material", 390)]
    [InlineData("material", 1280)]
    [InlineData("fluent", 390)]
    [InlineData("fluent", 1280)]
    [InlineData("cupertino", 390)]
    [InlineData("cupertino", 1280)]
    public async Task TheRecoveryDialogFitsEachDesignAndWidth(string style, int width)
    {
        // Arrange
        var recovery = await OpenRecoveryAsync(390);
        await recovery.GoDownAsync();
        var page = recovery.Page;
        var dialog = ConnectionDialog(page);
        await dialog.GetByText("You may need to sign in again", new() { Exact = false }).WaitForAsync();

        // Act
        await page.Locator("html").EvaluateAsync("(html, style) => html.dataset.design = style", style);
        await page.SetViewportSizeAsync(width, 850);

        // Assert
        await Expect(dialog.GetByRole(AriaRole.Button, new() { Name = "Retry" })).ToBeInViewportAsync();
        var bounds = (await dialog.BoundingBoxAsync())!;
        Assert.True(bounds.X >= 0 && bounds.X + bounds.Width <= width);
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task AfterAStaleSessionTheVisibleTabReloadsOnceToTheSameAddress(int width)
    {
        // Arrange
        var recovery = await OpenRecoveryAsync(width);
        await recovery.GoDownAsync();
        var page = recovery.Page;
        await ConnectionDialog(page).GetByText("You may need to sign in again", new() { Exact = false }).WaitForAsync();
        var visibilityChanges = await page.EvaluateAsync<int>("window.recoveryVisibilityChanges");

        // Act
        var reload = await recovery.RecoverAsync();

        // Assert
        Assert.Equal(0, visibilityChanges);
        Assert.Equal(200, reload.Status);
        Assert.Equal(recovery.Address, page.Url);
        Assert.Equal(1, recovery.Navigations);
        await Expect(ConnectionDialog(page)).ToBeHiddenAsync();
    }

    [BrowserTheory]
    [InlineData(390)]
    public async Task ARecoveredTabStillAppliesDesignChanges(int width)
    {
        // Arrange
        var recovery = await OpenRecoveryAsync(width);
        await recovery.GoDownAsync();
        await ConnectionDialog(recovery.Page).GetByText("You may need to sign in again", new() { Exact = false }).WaitForAsync();
        await recovery.RecoverAsync();

        // Act
        await recovery.Page.GetByLabel("Design").SelectOptionAsync("cupertino");

        // Assert
        await Expect(recovery.Page.Locator("html")).ToHaveAttributeAsync("data-design", "cupertino");
    }

    private const string ReadStyleParts = """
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
        """;

    private const string ReadContrast = """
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
        """;

    private string Url(string path) => new Uri(host.Origin, path).AbsoluteUri;

    private static string Other(string style) => style == "fluent" ? "material" : "fluent";

    private static Task<bool> IsFocusedAsync(ILocator locator) =>
        locator.EvaluateAsync<bool>("element => element === document.activeElement");

    private static ILocator AgentsSections(IPage page) => page.GetByRole(AriaRole.Navigation, new() { Name = "Agents sections" });

    private static ILocator Section(ILocator sections, string name) => sections.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });

    private static ILocator NeedsAttention(IPage page) => page.GetByRole(AriaRole.Group, new() { Name = "Activity summary" })
        .GetByRole(AriaRole.Button, new() { Name = "1 Needs attention" });

    private static ILocator BuiltInAgent(IPage page) => page.GetByRole(AriaRole.List, new() { Name = "Agent definitions" })
        .GetByRole(AriaRole.Button, new() { Name = "Fixture morning briefing (version 1) Built-in" });

    private static ILocator Templates(IPage page) => page.GetByRole(AriaRole.List, new() { Name = "Built-in templates" });

    private static ILocator AddTool(IPage page) => page.GetByRole(AriaRole.Button, new() { Name = "Add tool", Exact = true });

    private static ILocator ToolPicker(IPage page) => page.GetByRole(AriaRole.Combobox, new() { Name = "Tool to add" });

    private static ILocator FeedSource(IPage page) =>
        page.GetByRole(AriaRole.Combobox, new() { Name = "Fixture feed reader source (Followed feed)" });

    private static ILocator NotesSource(IPage page) =>
        page.GetByRole(AriaRole.Textbox, new() { Name = "Fixture notes reader source (Plugin source)" });

    private static ILocator RequireNotesSource(IPage page) =>
        page.Locator("[data-tool-id='fixture.notes']").GetByRole(AriaRole.Checkbox, new() { Name = "Require a source to run" });

    private static ILocator SelectedRunNode(IPage page) =>
        page.GetByRole(AriaRole.Tree, new() { Name = "Run agent tree" }).Locator("[aria-selected=true]");

    private static ILocator RunExcerpt(IPage page) => page.GetByText("<strong>Fixture excerpt</strong>", new() { Exact = true });

    private static ILocator DashboardNavigation(IPage page) => page.GetByRole(AriaRole.Navigation, new() { Name = "Dashboard navigation" });

    private static ILocator ConnectionDialog(IPage page) => page.GetByRole(AriaRole.Dialog, new() { Name = "Dashboard connection" });

    private async Task<IPage> OpenAsync(Guid owner, ViewportSize viewport, string? preseed = null)
    {
        var context = await chromium.NewContextAsync(new() { ViewportSize = viewport });
        _contexts.Add(context);
        await context.ServeSubresourcesAsync(host.Origin);
        await context.AddCookiesAsync([new() { Name = FixtureAuthentication.Cookie, Value = owner.ToString("D"), Url = host.Origin.AbsoluteUri }]);
        if (preseed is not null)
            await context.AddInitScriptAsync(preseed);
        return await context.NewPageAsync();
    }

    private async Task<IPage> OpenAgentsAsync(string style, int width, IUserAgents agents, ICopilotSessionsPaneSource? sessions, string? path)
    {
        var designs = new FakeDesignStyles();
        designs.Save(Alice, style);
        host.Use(designs, agents, sessions: sessions);
        var page = await OpenAsync(Alice, new() { Width = width, Height = 850 });
        var origin = host.Origin;
        await page.RouteAsync("**/*", route => route.Request.Url.StartsWith(origin.AbsoluteUri, StringComparison.Ordinal)
            ? route.FallbackAsync() : route.AbortAsync());
        if (path is not null)
        {
            await page.GotoAsync(Url(path));
            await page.WaitForDashboardNavigationReadyAsync();
        }
        return page;
    }

    private Task<IPage> OpenActivityAsync(string style, int width, string? path = null)
    {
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
        return OpenAgentsAsync(style, width, agents, sessions, path);
    }

    private async Task<(IPage Page, IUserAgents Agents)> OpenMyAgentsAsync(string style, int width)
    {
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
        var page = await OpenAgentsAsync(style, width, agents, sessions: null, "/agents");
        await Section(AgentsSections(page), "My agents").ClickAsync();
        return (page, agents);
    }

    private async Task<(IPage Page, IUserAgents Agents)> OpenNewAgentAsync(string style, int width)
    {
        var (page, agents) = await OpenMyAgentsAsync(style, width);
        await page.GetByRole(AriaRole.Button, new() { Name = "New agent", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Textbox, new() { Name = "Agent name" }).WaitForAsync();
        return (page, agents);
    }

    private static async Task RemoveBuiltInAgentAsync(IPage page)
    {
        await BuiltInAgent(page).PressAsync("Enter");
        await page.GetByRole(AriaRole.Button, new() { Name = "Remove", Exact = true }).PressAsync("Enter");
        await page.GetByRole(AriaRole.Button, new() { Name = "Confirm removal" }).PressAsync("Enter");
        await BuiltInAgent(page).WaitForAsync(new() { State = WaitForSelectorState.Detached });
    }

    private static async Task AddFeedAndNotesToolsAsync(IPage page)
    {
        await ToolPicker(page).SelectOptionAsync("fixture.feed");
        await AddTool(page).ClickAsync();
        await FeedSource(page).SelectOptionAsync("feed-2");
        await ToolPicker(page).SelectOptionAsync("fixture.notes");
        await AddTool(page).ClickAsync();
        await NotesSource(page).WaitForAsync();
    }

    private async Task<(IPage Page, Guid Run)> OpenRunTreeAsync(string style, int width)
    {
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
        host.Use(designs, agents);
        return (await OpenAsync(Alice, new() { Width = width, Height = 850 }), run);
    }

    private async Task<IPage> OpenSettingsAsync(string style, int width, string saved, string? path = null)
    {
        var designs = new FakeDesignStyles();
        designs.Save(Alice, saved);
        host.Use(designs);
        var page = await OpenAsync(Alice, new() { Width = width, Height = 850 });
        if (path is not null)
        {
            await page.GotoAsync(Url(path));
            await page.WaitForDashboardNavigationReadyAsync();
        }
        return page;
    }

    // Opens Settings with another style saved and chooses this one there, as the owner would.
    private async Task<IPage> ChooseDesignAsync(string style, int width)
    {
        var page = await OpenSettingsAsync(style, width, saved: Other(style), path: "/settings");
        await page.GetByLabel("Design").SelectOptionAsync(style);
        await page.WaitForSelectorAsync($"html[data-design={style}]", new() { State = WaitForSelectorState.Attached });
        return page;
    }

    private async Task<IPage> OpenProfileAsync(Guid owner, int width, ColorScheme scheme, string? path = null)
    {
        var page = await OpenAsync(owner, new() { Width = width, Height = 850 }, "localStorage.setItem('taylor-os.theme', 'violet')");
        await page.EmulateMediaAsync(new() { ColorScheme = scheme });
        if (path is not null)
        {
            await page.GotoAsync(Url(path));
            await page.WaitForDashboardNavigationReadyAsync();
        }
        return page;
    }

    private async Task<IPage> OpenWithTimeZoneAsync(int width)
    {
        var designs = new FakeDesignStyles();
        await designs.DisplayFor(Alice).SetThemeAsync("system", default);
        await designs.DisplayFor(Alice).SetTimeZoneAsync("Pacific/Auckland", default);
        host.Use(designs);
        return await OpenProfileAsync(Alice, width, ColorScheme.Dark, "/settings");
    }

    private async Task<IPage> OpenPhoneAppearanceWithFieldAsync(string style)
    {
        var designs = new FakeDesignStyles();
        designs.Save(Alice, style);
        host.Use(designs);
        var page = await OpenAsync(Alice, new() { Width = 390, Height = 850 });
        await page.GotoAsync(Url("/settings/appearance"));
        await page.WaitForDashboardNavigationReadyAsync();
        await page.Locator("main.tab-panel").EvaluateAsync("panel => { panel.appendChild(document.createElement('input')); }");
        return page;
    }

    private async Task<IPage> OpenStyleProbeAsync(string theme)
    {
        var designs = new FakeDesignStyles();
        await designs.DisplayFor(Alice).SetThemeAsync(theme, default);
        host.Use(designs);
        var page = await OpenAsync(Alice, new() { Width = 1280, Height = 850 });
        await page.GotoAsync(Url("/settings/appearance"));
        await page.WaitForDashboardNavigationReadyAsync();
        await page.Locator("main.tab-panel").EvaluateAsync(
            """
            panel => panel.insertAdjacentHTML("beforeend", `<div id="style-probe"><h2>Probe</h2>
                <button type="button" id="probe-secondary">Secondary</button>
                <button type="button" class="button-primary" id="probe-primary">Primary</button>
                <input id="probe-field" aria-label="Probe field" value="Text">
                <input id="probe-switch" type="checkbox" role="switch" aria-label="Probe switch"></div>`)
            """);
        return page;
    }

    private static async Task ChooseProbeStyleAsync(IPage page, string style)
    {
        await page.GetByLabel("Design").SelectOptionAsync(style);
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await page.Locator("#probe-field").FocusAsync();
    }

    private async Task<(IPage Page, Task<IWebSocketRoute> Socket)> OpenRoutedAppearanceAsync(int width)
    {
        host.Use(new FakeDesignStyles());
        var page = await OpenAsync(Alice, new() { Width = width, Height = 850 });
        var socket = new TaskCompletionSource<IWebSocketRoute>(TaskCreationOptions.RunContinuationsAsynchronously);
        await RouteCircuitsAsync(page, socket);
        await page.GotoAsync(Url("/settings/appearance"));
        await page.WaitForDashboardNavigationReadyAsync();
        return (page, socket.Task);
    }

    private async Task<Recovery> OpenRecoveryAsync(int width)
    {
        host.Use(new FakeDesignStyles());
        var page = await OpenAsync(Alice, new() { Width = width, Height = 850 });
        return await Recovery.OpenAsync(page, Url("/settings/appearance?source=recovery#design"));
    }

    private static Task RouteCircuitsAsync(IPage page, TaskCompletionSource<IWebSocketRoute> connected) =>
        page.RouteWebSocketAsync("**/_blazor?**", route =>
        {
            route.ConnectToServer();
            connected.TrySetResult(route);
        });

    /// <summary>
    /// Simulates a server restart for one page through routes: the circuit socket drops, negotiation and health report the
    /// server unavailable until it is ready again, and then negotiation rejects the stale session.
    /// </summary>
    private sealed class Recovery
    {
        private readonly TaskCompletionSource<IWebSocketRoute> _socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _down = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _navigated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _navigations;

        private Recovery(IPage page, string address) => (Page, Address) = (page, address);

        public IPage Page { get; }
        public string Address { get; }
        public ConcurrentQueue<long> AttemptsWhileDown { get; } = new();
        public int Navigations => Volatile.Read(ref _navigations);

        public static async Task<Recovery> OpenAsync(IPage page, string address)
        {
            var recovery = new Recovery(page, address);
            await RouteCircuitsAsync(page, recovery._socket);
            await page.RouteAsync("**/_blazor/negotiate?**", route =>
            {
                if (!recovery._down.Task.IsCompleted || recovery._navigated.Task.IsCompleted)
                    return route.ContinueAsync();
                if (recovery._ready.Task.IsCompleted)
                    return route.FulfillAsync(new() { Status = 401 });

                recovery.AttemptsWhileDown.Enqueue(Stopwatch.GetTimestamp());
                return route.FulfillAsync(new() { Status = 503, Body = "no available server" });
            });
            await page.RouteAsync("**/health", route => route.FulfillAsync(recovery._ready.Task.IsCompleted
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
            page.Request += (_, request) =>
            {
                if (request.IsNavigationRequest && request.Frame == page.MainFrame)
                {
                    Interlocked.Increment(ref recovery._navigations);
                    recovery._navigated.TrySetResult();
                }
            };
            return recovery;
        }

        /// <summary>Drops the circuit while the server is unavailable and returns once health reports it down.</summary>
        public async Task GoDownAsync()
        {
            _down.SetResult();
            var unavailable = Page.WaitForResponseAsync(response => response.Url.EndsWith("/health", StringComparison.Ordinal) && response.Status == 503);
            await (await _socket.Task.WaitAsync(TimeSpan.FromSeconds(10))).CloseAsync(new() { Code = 1011 });
            await unavailable;
        }

        /// <summary>Brings the server back with the session gone and returns the reload the page makes once negotiation rejects it.</summary>
        public async Task<IResponse> RecoverAsync()
        {
            var stale = Page.WaitForResponseAsync(response => response.Url.Contains("/_blazor/negotiate?", StringComparison.Ordinal) && response.Status == 401);
            var reload = Page.WaitForResponseAsync(response => response.Request.IsNavigationRequest && response.Request.Frame == Page.MainFrame);
            _ready.SetResult();
            await stale;
            var response = await reload;
            await Page.WaitForDashboardNavigationReadyAsync();
            return response;
        }
    }

    internal sealed record Scenario(FakeDesignStyles Designs, IUserAgents? Agents, bool ShowSki, ICopilotSessionsPaneSource? Sessions);

    /// <summary>
    /// Serves the real <c>App</c> once for the class with every pane these tests open. Each test chooses the scenario its
    /// fixture owners see; panes stay hidden for owners without their features. xUnit runs a class's tests one at a time,
    /// so they don't share that state concurrently.
    /// </summary>
    public sealed class Host : IAsyncLifetime
    {
        private WebApplication? _app;

        internal Scenario Scenario { get; private set; } = new(new FakeDesignStyles(), null, false, null);
        internal Uri Origin => new(_app!.Urls.Single());

        internal void Use(FakeDesignStyles designs, IUserAgents? agents = null, bool showSki = false, ICopilotSessionsPaneSource? sessions = null) =>
            Scenario = new(designs, agents, showSki, sessions);

        public async Task InitializeAsync() => _app = await StartAsync(this);

        public async Task DisposeAsync()
        {
            if (_app is not null)
                await _app.DisposeAsync();
        }
    }

    private static async Task<WebApplication> StartAsync(Host host)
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
            .AddScoped<ConnectionGroups>()
            .AddPaneView<AgentsPaneView>()
            .AddBrowserLocalePreferences().AddPaneView<SkiPaneView>().AddSingleton<ISkiResortCardRegion, AvalancheDangerRegion>();
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(Arg.Any<ChangeTopic>()).Returns(NullChangeToken.Singleton);
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        builder.Services.AddSingleton(changes).AddSingleton(failures).AddSingleton(TimeProvider.System)
            .AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>()
            .AddSingleton<TayOsUsers>(new Users(host));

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

    private sealed class Users(Host host) : TayOsUsers
    {
        public override ValueTask<IOpenTayOsUser> OpenAsync(TayOsUser owner, CancellationToken ct = default)
        {
            var (designs, agents, showSki, sessions) = host.Scenario;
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
