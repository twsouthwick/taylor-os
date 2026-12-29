using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PaneViewCompositionTests
{
    [Fact]
    public async Task RegisteredManageViewOrdersControlsAndPreservesTheirStateAcrossRefresh()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        context.Services.AddScoped<ActionProbe>().AddPaneView<ControlFixtureView>();
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var original = new PaneViewContext([DemoJob("Original")], null, default, default, OwnerId: Guid.NewGuid());
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, manager.Compose(original)));

        Assert.Equal("Control fixture", shell.Find("#pane-list [aria-label=Manage] [aria-current=true]").TextContent.Trim());
        Assert.Empty(shell.FindAll("#pane-list .pane-divider"));
        var region = shell.Find("[role=region][aria-label='Main content']");
        Assert.Equal(["First", "Second", "Third"],
            region.QuerySelectorAll(".control-text").Select(control => control.TextContent));
        Assert.DoesNotContain("Hidden", region.TextContent);
        var counter = shell.FindComponent<CounterControl>().Instance;
        await shell.Find("button[data-counter]").ClickAsync(new());
        Assert.Equal("Original: 1", shell.Find("button[data-counter]").TextContent);

        shell.Render(p => p.Add(c => c.Tabs, manager.Compose(original with { WorkItems = [DemoJob("Refreshed")] })));
        Assert.Same(counter, shell.FindComponent<CounterControl>().Instance);
        Assert.Equal("Refreshed: 1", shell.Find("button[data-counter]").TextContent);
    }

    [Fact]
    public async Task UnsupportedControlAndFailingActionAreIsolatedFromSiblingControls()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        context.Services.AddLogging().AddScoped<ActionProbe>().AddPaneView<ControlFixtureView>();
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var paneContext = new PaneViewContext([DemoJob("Ready")], "show failures", default, default);
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, manager.Compose(paneContext)));

        Assert.Single(shell.FindAll("[data-state=control-error][role=alert]"));
        await shell.FindAll("button").Single(button => button.TextContent.Trim() == "Fail action").ClickAsync(new());
        Assert.Equal(2, shell.FindAll("[data-state=control-error][role=alert]").Count);
        await shell.Find("button[data-counter]").ClickAsync(new());
        Assert.Equal("Ready: 1", shell.Find("button[data-counter]").TextContent);
    }

    [Fact]
    public async Task OwnerTransitionClearsControlStateAndCancelsThePreviousOwnersTypedAction()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        context.Services.AddScoped<ActionProbe>().AddPaneView<ControlFixtureView>();
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var action = context.Services.GetRequiredService<ActionProbe>();
        var previousOwnersJob = DemoJob("Former owner");
        var previous = new PaneViewContext([previousOwnersJob], null, default, default, OwnerId: Guid.NewGuid());
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, manager.Compose(previous)));
        var formerController = shell.FindComponent<ControlFixture>().Instance;
        await shell.Find("button[data-counter]").ClickAsync(new());
        var click = shell.FindAll("button").Single(button => button.TextContent.Trim() == "Process").ClickAsync(new());
        Assert.Same(previousOwnersJob, await action.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        shell.Render(p => p.Add(c => c.Tabs, manager.Compose(previous with
        {
            OwnerId = Guid.NewGuid(),
            WorkItems = [DemoJob("Current owner")],
        })));
        await click.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(action.Cancelled);
        Assert.NotSame(formerController, shell.FindComponent<ControlFixture>().Instance);
        Assert.DoesNotContain("Former owner", shell.Markup);
        Assert.Equal("Current owner: 0", shell.Find("button[data-counter]").TextContent);
    }

    private static WorkItemProgress DemoJob(string title) =>
        new("same-id", "test", title, WorkItemStatus.Running, 25, "", DateTimeOffset.UnixEpoch, [], []);

    private sealed class ControlFixtureView : ControlPaneView<ControlFixture>, IPaneView
    {
        public override string Id => "control-fixture";
        public bool IsDefaultRoute => true;
        public override string Title => "Control fixture";
        public override string Icon => "";
        public PaneGroup Group => PaneGroup.Manage;
    }

    private sealed class ActionProbe
    {
        public TaskCompletionSource<WorkItemProgress> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled { get; set; }
    }

    private sealed record UnsupportedControl() : PaneControl("unsupported", PaneRegion.Main);

    private sealed class ControlFixture : ControlPane
    {
        [Inject] private ActionProbe Probe { get; set; } = default!;

        protected override IEnumerable<PaneControl> DescribeControls()
        {
            var job = Assert.Single(Context.WorkItems);
            yield return new PaneTextControl("second", PaneRegion.Main, "Second");
            yield return new PaneTextControl("first", PaneRegion.Main, "First") { Order = -1 };
            yield return new PaneTextControl("hidden", PaneRegion.Main, "Hidden") { Visible = false };
            yield return new PaneTextControl("third", PaneRegion.Main, "Third");
            yield return PaneControl.For<CounterControl, string>("counter", PaneRegion.Main, job.Title);
            yield return new PaneButtonControl("process", PaneRegion.CommandActions, new("Process", Bind(job, ProcessAsync)));
            if (Context.AccountsOutcome is not null)
            {
                yield return new UnsupportedControl();
                yield return new PaneButtonControl("fail", PaneRegion.Main,
                    new("Fail action", Handle(() => throw new InvalidOperationException("Action failed"))));
            }
        }

        private async Task ProcessAsync(WorkItemProgress job)
        {
            Probe.Started.TrySetResult(job);
            try
            {
                await Probe.Release.Task.WaitAsync(Lifetime);
            }
            catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
            {
                Probe.Cancelled = true;
            }
        }
    }

    private sealed class CounterControl : PaneControlComponent<string>
    {
        private int _count;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "data-counter", "");
            builder.AddAttribute(2, "onclick", EventCallback.Factory.Create(this, () => _count++));
            builder.AddContent(3, $"{Model}: {_count}");
            builder.CloseElement();
        }
    }

    [Fact]
    public async Task DashboardNavigationMarksOnlyTheDisplayedPaneCurrent()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, ComposeNavigationTabs(context)));

        Assert.Equal("Today", shell.Find("nav [aria-current=true]").TextContent.Trim());

        await FollowAsync(context, shell, "nav a[href='./mail']");

        Assert.Equal("Mail", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("mail::", shell.Find("main .control-text").TextContent);
    }

    [Fact]
    public async Task CompactNavigationKeepsBothGroupsAndTheSelectedPaneAcrossReload()
    {
        await using var context = new BunitContext();
        var browser = context.AddDashboardShell();
        var tabs = ComposeNavigationTabs(context, manage: true);
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, tabs).Add(c => c.ShowActivePane, false));
        Assert.Equal("true", shell.Find(".pane-list-toggle").GetAttribute("aria-expanded"));

        await shell.Find(".pane-list-toggle").ClickAsync(new());
        Assert.Equal("false", shell.Find(".pane-list-toggle").GetAttribute("aria-expanded"));
        Assert.Equal("pane-list", shell.Find(".pane-list-toggle").GetAttribute("aria-controls"));
        Assert.Equal("Today", shell.Find("#pane-list [aria-current=true]").GetAttribute("aria-label"));
        Assert.Equal("◷", shell.Find("#pane-list [aria-current=true] [aria-hidden=true]").TextContent);
        Assert.Equal("Mail", shell.Find("#pane-list a[aria-label=Mail]").GetAttribute("title"));
        Assert.Equal("Queue", shell.Find("#pane-list [aria-label=Manage] a").GetAttribute("aria-label"));
        Assert.Single(shell.FindAll("#pane-list .pane-divider"));

        var saved = Assert.IsType<bool>(Assert.Single(browser.Invocations["save"]).Arguments[0]);
        await using var reloadedContext = new BunitContext();
        var reloadedBrowser = reloadedContext.AddDashboardShell(collapsed: saved);
        var reloadedTabs = ComposeNavigationTabs(reloadedContext, manage: true);
        reloadedContext.Services.GetRequiredService<NavigationManager>().NavigateTo("queue");
        var reloaded = reloadedContext.Render<DashboardShell>(p => p.Add(c => c.Tabs, reloadedTabs)
            .Add(c => c.ShowActivePane, false));
        Assert.Equal("false", reloaded.Find(".pane-list-toggle").GetAttribute("aria-expanded"));
        Assert.Equal(["Today", "Mail", "Queue"],
            reloaded.FindAll("#pane-list a").Select(entry => entry.GetAttribute("aria-label")));
        Assert.Equal("Queue", reloaded.Find("#pane-list [aria-current=true]").GetAttribute("aria-label"));

        await reloaded.Find(".pane-list-toggle").ClickAsync(new());
        Assert.Equal("true", reloaded.Find(".pane-list-toggle").GetAttribute("aria-expanded"));
        Assert.False(Assert.IsType<bool>(Assert.Single(reloadedBrowser.Invocations["save"]).Arguments[0]));
    }

    [Fact]
    public async Task NarrowNavigationClosesOnEscapeOrSelection()
    {
        await using var context = new BunitContext();
        var browser = context.AddDashboardShell(narrow: true, collapsed: true);
        var focus = context.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true);
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, ComposeNavigationTabs(context, manage: true)));
        Assert.True(shell.Find("#pane-list").HasAttribute("hidden"));
        var trigger = Assert.Single(shell.FindAll("button[aria-controls=pane-list]"));
        Assert.False(trigger.HasAttribute("aria-label"));
        Assert.Equal("false", trigger.GetAttribute("aria-expanded"));
        Assert.Equal("Today", trigger.QuerySelector(".pane-chip-title")!.TextContent);
        Assert.Equal("Switch pane", trigger.QuerySelector(".visually-hidden")!.TextContent.Trim());
        Assert.Equal("◷", trigger.QuerySelector(".pane-chip-icon[aria-hidden=true]")!.TextContent);
        Assert.NotNull(trigger.QuerySelector("svg.pane-chip-chevron[aria-hidden=true]"));
        Assert.Empty(shell.FindAll(".header-status"));
        Assert.Empty(shell.FindAll(".picker-status"));

        await trigger.ClickAsync(new());
        Assert.Equal("true", shell.Find(".pane-list-toggle").GetAttribute("aria-expanded"));
        Assert.False(shell.Find("#pane-list").HasAttribute("hidden"));
        Assert.Single(shell.FindAll("#pane-list .pane-divider"));
        await shell.Find("#pane-list [aria-label=Manage] a").KeyDownAsync(new KeyboardEventArgs { Key = "Escape" });
        Assert.True(shell.Find("#pane-list").HasAttribute("hidden"));
        Assert.Single(focus.Invocations);

        await shell.Find(".pane-list-toggle").ClickAsync(new());
        await FollowAsync(context, shell, "#pane-list [aria-label=Manage] a");
        Assert.True(shell.Find("#pane-list").HasAttribute("hidden"));
        Assert.Equal("Queue", shell.Find(".pane-list-toggle .pane-chip-title").TextContent);
        Assert.Equal("workstreams::", shell.Find("main .control-text").TextContent);
        Assert.Equal(2, focus.Invocations.Count);
        Assert.DoesNotContain(browser.Invocations, invocation => invocation.Identifier == "save");

        await shell.Find(".pane-list-toggle").ClickAsync(new());
        Assert.True(shell.Find("#pane-list [aria-current=true]").HasAttribute("blazor:onclick:preventDefault"));
        Assert.False(shell.Find("#pane-list a:not([aria-current])").HasAttribute("blazor:onclick:preventDefault"));
        await shell.Find("#pane-list [aria-current=true]").ClickAsync(new());
        Assert.True(shell.Find("#pane-list").HasAttribute("hidden"));
        Assert.Equal("Queue", shell.Find(".pane-list-toggle .pane-chip-title").TextContent);
        Assert.Equal(3, focus.Invocations.Count);
    }

    [Fact]
    public async Task NarrowPickerUsesTheUnavailablePanesIconAndTitle()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell(narrow: true);
        context.Services.AddSingleton(new TayOs.Weather.WeatherOptions { Enabled = true }).AddPaneViews();
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var tabs = manager.Compose(new([], null, default, default), new HashSet<string> { "weather" });
        Assert.DoesNotContain(tabs, tab => tab.Id == "weather");
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("weather");
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, tabs));

        Assert.Equal("Weather", shell.Find(".pane-chip-title").TextContent);
        Assert.Equal("☀", shell.Find(".pane-chip-icon").TextContent);
        Assert.Equal("Set up Weather in Settings", shell.Find(".pane-unavailable a[href='./settings/connections/weather/add']").TextContent);
    }

    [Fact]
    public async Task WorkStatusLinksToQueueAndRouteChangesDismissTheDrawer()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell(narrow: true);
        context.Services.AddPaneViews();
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var item = new WorkItemProgress("job-1", "test", "Test job", WorkItemStatus.Queued, 0,
            "Queued", DateTimeOffset.UnixEpoch, [], []);
        var shell = context.Render<DashboardShell>(p => p
            .Add(c => c.Tabs, manager.Compose(new([item], null, default, default)))
            .Add(c => c.WorkItems, [item])
            .Add(c => c.ShowActivePane, false));

        var status = shell.Find("a.header-status");
        Assert.Contains("0 running / 1 queued", status.TextContent);
        Assert.Contains("View Queue", status.TextContent);
        Assert.Equal("./queue", status.GetAttribute("href"));
        var pickerStatus = shell.Find(".pane-picker a.picker-status");
        Assert.Equal("./queue", pickerStatus.GetAttribute("href"));
        Assert.Equal("Queue: 0 running / 1 queued", pickerStatus.GetAttribute("aria-label"));
        Assert.Equal("0 running / 1 queued", pickerStatus.QuerySelector(".picker-status-detail")!.TextContent);

        await shell.Find(".pane-list-toggle").ClickAsync(new());
        await FollowAsync(context, shell, ".picker-status");

        Assert.True(shell.Find("#pane-list").HasAttribute("hidden"));
        Assert.Equal("Queue", shell.Find(".pane-list-toggle .pane-chip-title").TextContent);
        var heading = Assert.Single(shell.FindAll("h1"));
        Assert.Equal("Dashboard: Queue", heading.GetAttribute("aria-label"));
        Assert.Equal("-1", heading.GetAttribute("tabindex"));

        await shell.Find(".pane-list-toggle").ClickAsync(new());
        Assert.True(shell.Find(".picker-status").HasAttribute("blazor:onclick:preventDefault"));
        await shell.Find(".picker-status").ClickAsync(new());
        Assert.True(shell.Find("#pane-list").HasAttribute("hidden"));

        shell.Render(p => p.Add(c => c.WorkItems, [item with { Status = WorkItemStatus.Completed }]));
        Assert.Empty(shell.FindAll(".header-status"));
        Assert.Empty(shell.FindAll(".picker-status"));
        Assert.Contains(shell.FindAll("#pane-list a"), link => link.GetAttribute("href") == "./queue");
    }

    [Fact]
    public async Task PaneNavigationPreservesInAppSectionsWithoutPuttingThemInLinks()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        var tabs = ComposeNavigationTabs(context);
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, tabs));

        await shell.Find("main button").ClickAsync(new MouseEventArgs());

        Assert.Equal("Mail", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("mail:briefing:work", shell.Find("main .control-text").TextContent);

        await shell.Find("main button").ClickAsync(new MouseEventArgs());

        Assert.Equal("Today", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("today:status:work", shell.Find("main .control-text").TextContent);
        Assert.EndsWith("/today", context.Services.GetRequiredService<NavigationManager>().Uri);
    }

    private static Task FollowAsync(BunitContext ui, IRenderedComponent<DashboardShell> shell, string selector) =>
        shell.InvokeAsync(() => ui.Services.GetRequiredService<NavigationManager>().NavigateTo(shell.Find(selector).GetAttribute("href")!));

    private static IReadOnlyList<DashboardTab> ComposeNavigationTabs(BunitContext ui, bool manage = false)
    {
        List<IPaneView> panes = [new NavigationTestPaneView("today", "Today"), new NavigationTestPaneView("mail", "Mail")];
        if (manage)
            panes.Add(new NavigationTestPaneView("workstreams", "Queue", PaneGroup.Manage, "queue"));
        ui.Services.AddSingleton(new PaneRoutes(panes));
        return new PaneViewManager(panes).Compose(new([], null, default, default));
    }

    private sealed class NavigationTestPaneView(string id, string title, PaneGroup group = PaneGroup.Main, string? segment = null) : ControlPaneView<NavigationTestPane>, IPaneView
    {
        public override string Id => id;
        public override string Title => title;
        public override string Icon => "◷";
        public PaneGroup Group => group;
        public string RouteSegment => segment ?? Id;
        public bool IsDefaultRoute => Id == "today";
    }

    private sealed class NavigationTestPane : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls()
        {
            var navigation = Navigation!;
            var current = navigation.Current;
            var destination = current.PaneId == "mail"
                ? new PaneDestination("today", "status", "work")
                : PaneDestination.MailBriefing("work");
            yield return new PaneButtonControl("navigate", PaneRegion.Main, new("Navigate", Bind(destination, navigation.Navigate.InvokeAsync)));
            yield return new PaneTextControl("destination", PaneRegion.Main, $"{current.PaneId}:{current.Section}:{current.Account}");
        }
    }

    [Fact]
    public async Task OwnerPagesComeFirstAndTheRootFollowsTheFirstVisiblePage()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        PaneEntry[] entries =
        [
            new("hidden", "Hidden", "☆", PageHostTestPaneView.Page("hidden")) { InNavigation = false },
            new("a", "Alpha", "◷", PageHostTestPaneView.Page("a")),
            new("b", "Beta", "▦", PageHostTestPaneView.Page("b")),
        ];
        var tabs = ComposePageTabs(context, entries);
        var landing = new PaneVisibilitySnapshot(new HashSet<string>(), true) { Entries = entries }.Landing;
        Assert.Equal(PageHostTestPaneView.Page("a"), landing);

        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, tabs));
        Assert.Equal("Today", shell.Find("nav [aria-current=true]").TextContent.Trim());

        shell.Render(p => p.Add(c => c.Landing, landing));
        Assert.Equal(["Alpha", "Beta", "Today", "Mail"], shell.FindAll("#pane-list a").Select(link => link.TextContent.Trim()));
        Assert.Equal("Alpha", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("./p/a", shell.Find("nav [aria-current=true]").GetAttribute("href"));
        Assert.Equal("Alpha", shell.Find(".pane-chip-title").TextContent);
        Assert.Equal("page:a", shell.Find("main .control-text").TextContent);

        await FollowAsync(context, shell, "nav a[href='./p/b']");
        Assert.Equal("Beta", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("page:b", shell.Find("main .control-text").TextContent);
        Assert.EndsWith("/p/b", context.Services.GetRequiredService<NavigationManager>().Uri);

        // A hidden page stays reachable at its route under its own title.
        await shell.InvokeAsync(() => context.Services.GetRequiredService<NavigationManager>().NavigateTo("p/hidden"));
        Assert.Empty(shell.FindAll("nav [aria-current=true]"));
        Assert.Equal("Hidden", shell.Find(".pane-chip-title").TextContent);
        Assert.Equal("page:hidden", shell.Find("main .control-text").TextContent);

        await FollowAsync(context, shell, "nav a[href='./today']");
        Assert.Equal("Today", shell.Find("nav [aria-current=true]").TextContent.Trim());
    }

    [Fact]
    public async Task EntriesComeFromTheirSourcePaneAndSurviveATransientReadFailure()
    {
        var host = new PageHostTestPaneView { Entries = [new("a", "Alpha", "◷", PageHostTestPaneView.Page("a"))] };
        var manager = new PaneViewManager([new NavigationTestPaneView("today", "Today"), host]);
        var user = Substitute.For<ITayOsUser>();
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<TimeoutException>()).Returns(true);
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        var first = await manager.ReadVisibilityAsync(user, failures, logger, null, default);
        Assert.Equal(["a"], first.Entries.Select(entry => entry.Id));

        host.Failure = new TimeoutException();
        var second = await manager.ReadVisibilityAsync(user, failures, logger, first, default);
        Assert.Equal(["a"], second.Entries.Select(entry => entry.Id));
        Assert.Empty((await manager.ReadVisibilityAsync(user, failures, logger, null, default)).Entries);

        var tabs = manager.Compose(new([], null, default, default), entries: first.Entries);
        Assert.Equal(["page:a", "today", "page"], tabs.Select(tab => tab.Id));
        Assert.Equal(PageHostTestPaneView.Page("a"), tabs[0].Destination);
        Assert.True(tabs[0].KeysContentByItem);
    }

    [Fact]
    public async Task TemplateEntriesRenderTheirTemplateAndLeaveNavigationWhileItsPaneIsHidden()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        var template = new TemplateTestPaneView();
        var host = new PageHostTestPaneView
        {
            Entries =
            [
                new("t", "Starter", "◷", PageHostTestPaneView.Page("t")) { Content = template.Content, RequiresPane = template.Id },
                new("b", "Blank", "▦", PageHostTestPaneView.Page("b")),
            ]
        };
        List<IPaneView> panes = [template, new NavigationTestPaneView("mail", "Mail"), host];
        context.Services.AddSingleton(new PaneRoutes(panes));
        var manager = new PaneViewManager(panes);
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        var available = await manager.ReadVisibilityAsync(Substitute.For<ITayOsUser>(), Substitute.For<IPaneFailures>(), logger, null, default);
        Assert.Equal([true, true], available.Entries.Select(entry => entry.InNavigation));
        template.Available = false;
        var hidden = await manager.ReadVisibilityAsync(Substitute.For<ITayOsUser>(), Substitute.For<IPaneFailures>(), logger, null, default);
        Assert.Equal([false, true], hidden.Entries.Select(entry => entry.InNavigation));
        Assert.Equal(PageHostTestPaneView.Page("b"), hidden.Landing);

        var tabs = manager.Compose(new([], null, default, default), available.HiddenPanes, available.Entries);
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, tabs));
        await shell.InvokeAsync(() => context.Services.GetRequiredService<NavigationManager>().NavigateTo("p/t"));
        Assert.Equal("Starter", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("template:t", shell.Find("main .control-text").TextContent);

        await FollowAsync(context, shell, "nav a[href='./p/b']");
        Assert.Equal("page:b", shell.Find("main .control-text").TextContent);
    }

    private sealed class TemplateTestPaneView : ControlPaneView<TemplateTestPane>, IPaneView
    {
        public bool Available { get; set; } = true;
        public override string Id => "starter";
        public override string Title => "Starter";
        public override string Icon => "◷";
        public PaneGroup Group => PaneGroup.RouteOnly;
        public PaneVisibility Visibility => new(UserFeatureRequirement.Any([(_, _) => Task.FromResult(Available)]));
    }

    private sealed class TemplateTestPane : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls()
        {
            yield return new PaneTextControl("destination", PaneRegion.Main, $"template:{Navigation!.Current.ItemId}");
        }
    }

    private static IReadOnlyList<DashboardTab> ComposePageTabs(BunitContext ui, IReadOnlyList<PaneEntry> entries)
    {
        List<IPaneView> panes = [new NavigationTestPaneView("today", "Today"), new NavigationTestPaneView("mail", "Mail"), new PageHostTestPaneView()];
        ui.Services.AddSingleton(new PaneRoutes(panes));
        return new PaneViewManager(panes).Compose(new([], null, default, default), entries: entries);
    }

    private sealed class PageHostTestPaneView : ControlPaneView<PageHostTestPane>, IPaneView, IPaneEntrySource
    {
        private static readonly PaneDetailRoute[] Routes =
        [
            new("{pageId}", PaneRouteParameter.Create<string>("pageId",
                (string segment, out string id) => { id = segment; return true; },
                (destination, id) => destination with { ItemId = id },
                destination => destination.ItemId))
        ];

        public static PaneDestination Page(string id) => new("page", ItemId: id);
        public IReadOnlyList<PaneEntry> Entries { get; init; } = [];
        public Exception? Failure { get; set; }
        public override string Id => "page";
        public override string Title => "Page";
        public override string Icon => "▢";
        public PaneGroup Group => PaneGroup.RouteOnly;
        public string RouteSegment => "p";
        public IReadOnlyList<PaneDetailRoute> DetailRoutes => Routes;
        public bool KeysContentByItem => true;
        public ChangeTopic EntriesChanged { get; } = new("test.pages");

        public Task<IReadOnlyList<PaneEntry>> ReadEntriesAsync(ITayOsUser user, CancellationToken ct) =>
            Failure is { } failure ? Task.FromException<IReadOnlyList<PaneEntry>>(failure) : Task.FromResult(Entries);
    }

    private sealed class PageHostTestPane : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls()
        {
            yield return new PaneTextControl("destination", PaneRegion.Main, $"{Navigation!.Current.PaneId}:{Navigation.Current.ItemId}");
        }
    }

    [Fact]
    public async Task SelectingAMessageWhoseAliasIsntRouteSafeOpensAndReloadsItsDetail()
    {
        const string Alias = "sample:test-provider";
        await using var context = new BunitContext();
        context.AddDashboardShell();
        var messageTabs = ComposeMessageTabs(context);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("mail");
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, messageTabs));
        Assert.Equal("mail::", shell.Find("main .control-text").TextContent);

        await shell.Find("main button").ClickAsync(new MouseEventArgs());

        var uri = context.Services.GetRequiredService<NavigationManager>().Uri;
        Assert.Contains("/mail/accounts/~", uri);
        Assert.Equal($"mail:{Alias}:m1", shell.Find("main .control-text").TextContent);

        await using var reloaded = new BunitContext();
        reloaded.AddDashboardShell();
        var tabs = ComposeMessageTabs(reloaded);
        reloaded.Services.GetRequiredService<NavigationManager>().NavigateTo(uri);
        var reloadedShell = reloaded.Render<DashboardShell>(p => p.Add(c => c.Tabs, tabs));
        Assert.Equal($"mail:{Alias}:m1", reloadedShell.Find("main .control-text").TextContent);
    }

    private static IReadOnlyList<DashboardTab> ComposeMessageTabs(BunitContext ui)
    {
        List<IPaneView> panes = [new NavigationTestPaneView("today", "Today"), new MessageTestPaneView()];
        ui.Services.AddSingleton(new PaneRoutes(panes));
        return new PaneViewManager(panes).Compose(new([], null, default, default));
    }

    private sealed class MessageTestPaneView : ControlPaneView<MessageTestPane>, IPaneView
    {
        public override string Id => "mail";
        public override string Title => "Mail";
        public override string Icon => "✉";
        public IReadOnlyList<PaneDetailRoute> DetailRoutes { get; } = new TayOs.Components.Panes.Mail.MailPaneView().DetailRoutes;
    }

    private sealed class MessageTestPane : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls()
        {
            var navigation = Navigation!;
            var current = navigation.Current;
            yield return new PaneButtonControl("open", PaneRegion.Main, new("Open",
                Bind(PaneDestination.MailMessage("sample:test-provider", "m1"), navigation.Navigate.InvokeAsync)));
            yield return new PaneTextControl("destination", PaneRegion.Main, $"{current.PaneId}:{current.Account}:{current.ItemId}");
        }
    }

    [Fact]
    public async Task TodayOpensTheSelectedJobInDashboardQueue()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        context.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true);
        context.Services.AddLogging().AddPaneViews();
        var user = context.CascadeUser(Guid.NewGuid(), Substitute.For<IOwnerChanges>());
        user.Features.Set(Substitute.For<IAgentOrchestratorService>());
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var failed = new WorkItemProgress(Guid.NewGuid().ToString("D"), "test", "Failed job", WorkItemStatus.Failed, 25,
            "Job did not finish", DateTimeOffset.UnixEpoch, [], []);
        var other = failed with { Id = Guid.NewGuid().ToString("D"), Title = "Other job", Status = WorkItemStatus.Completed };
        var paneContext = new PaneViewContext([other, failed], null, default, default);
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, manager.Compose(paneContext)));

        await shell.Find("button[aria-label='View Failed job in Queue']").ClickAsync(new MouseEventArgs());

        Assert.Equal("Queue", shell.Find("#pane-list [aria-label=Manage] [aria-current=true]").TextContent.Trim());
        Assert.EndsWith($"/queue/jobs/{failed.Id}", context.Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal("Failed job", shell.Find(".job-row[aria-current=true] .job-row__title").TextContent);
        Assert.Equal("Job did not finish", shell.Find(".job-detail__message").TextContent);

        await shell.FindAll(".job-row")[0].ClickAsync(new MouseEventArgs());
        shell.Render(parameters => parameters.Add(component => component.Tabs,
            manager.Compose(paneContext with { WorkItems = [other, failed with { Message = "New status" }] })));
        Assert.Equal("Other job", shell.Find(".pane-detail h3").TextContent);
        Assert.EndsWith($"/queue/jobs/{other.Id}", context.Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task QueueInvokesCancelOnlyAfterExplicitConfirmationOnADirectJobLink()
    {
        await using var context = new BunitContext();
        context.AddDashboardShell();
        context.Services.AddPaneViews();
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var workItem = new WorkItemProgress(
            Guid.NewGuid().ToString("D"),
            "test",
            "Test job",
            WorkItemStatus.Running,
            25,
            "In progress",
            DateTimeOffset.UtcNow,
            [],
            []);
        WorkItemProgress? cancelled = null;
        var paneContext = new PaneViewContext(
            [workItem],
            null,
            EventCallback.Factory.Create<WorkItemProgress>(context, item => cancelled = item),
            default);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo($"queue/jobs/{workItem.Id}");
        var tab = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, manager.Compose(paneContext))
            .Add(component => component.WorkItems, paneContext.WorkItems));

        Assert.Equal("Queue", tab.Find("main h2").TextContent.Trim());
        Assert.Contains("Test job", tab.Markup);
        await tab.Find("button[aria-label='Cancel job: Test job']").ClickAsync(new MouseEventArgs());
        Assert.Null(cancelled);
        await tab.Find(".action-confirmation__actions button[data-action=destructive]").ClickAsync(new MouseEventArgs());

        Assert.Same(workItem, cancelled);
    }
}
