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
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PaneViewCompositionTests
{
    [Fact]
    public async Task RegisteredSettingsViewOrdersControlsAndPreservesTheirStateAcrossRefresh()
    {
        await using var context = new BunitContext();
        context.Services.AddPaneView<ControlFixtureView>();
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var original = new PaneViewContext([DemoJob("Original")], null, default, default, OwnerId: Guid.NewGuid());
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, manager.Compose(original)));

        Assert.Equal("Test section", shell.Find("nav[aria-label='Settings navigation'] [aria-current=page]").TextContent);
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
        context.Services.AddLogging().AddPaneView<ControlFixtureView>();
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
        context.Services.AddPaneView<ControlFixtureView>();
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
        public override string Title => "Control fixture";
        public override string Icon => "";
        public string SettingsSection => "Test section";

        public static void RegisterServices(IServiceCollection services) => services.AddScoped<ActionProbe>();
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
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, ComposeNavigationTabs())
            .Add(component => component.DefaultTabId, "today"));

        Assert.Equal("Today", shell.Find("nav [aria-current=true]").TextContent.Trim());

        await shell.FindAll("nav button")[1].ClickAsync(new MouseEventArgs());

        Assert.Equal("Mail", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("mail::", shell.Find("main .control-text").TextContent);
    }

    [Fact]
    public async Task PaneNavigationPreservesSectionsAndResolvesTheLegacyOverviewAlias()
    {
        await using var context = new BunitContext();
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, ComposeNavigationTabs()).Add(c => c.DefaultTabId, "today"));

        await shell.Find("main button").ClickAsync(new MouseEventArgs());

        Assert.Equal("Mail", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("mail:briefing:work", shell.Find("main .control-text").TextContent);

        await shell.Find("main button").ClickAsync(new MouseEventArgs());

        Assert.Equal("Today", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("today:status:work", shell.Find("main .control-text").TextContent);
    }

    private static IReadOnlyList<DashboardTab> ComposeNavigationTabs() =>
        new PaneViewManager([new NavigationTestPaneView("today", "Today"), new NavigationTestPaneView("mail", "Mail")])
            .Compose(new([], null, default, default));

    private sealed class NavigationTestPaneView(string id, string title) : ControlPaneView<NavigationTestPane>, IPaneView
    {
        public override string Id => id;
        public override string Title => title;
        public override string Icon => "";
    }

    private sealed class NavigationTestPane : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls()
        {
            var navigation = Navigation!;
            var current = navigation.Current;
            var destination = current.PaneId == "mail"
                ? new PaneDestination("overview", "status", "work")
                : PaneDestination.MailBriefing("work");
            yield return new PaneButtonControl("navigate", PaneRegion.Main, new("Navigate", Bind(destination, navigation.Navigate.InvokeAsync)));
            yield return new PaneTextControl("destination", PaneRegion.Main, $"{current.PaneId}:{current.Section}:{current.Account}");
        }
    }

    [Fact]
    public async Task TodayOpensTheSelectedJobInSettingsQueue()
    {
        await using var context = new BunitContext();
        context.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true);
        context.Services.AddLogging().AddPaneViews(includeMail: false, includeCalendar: false);
        context.Services.AddSingleton(Substitute.For<IAgentOrchestratorService>());
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var failed = new WorkItemProgress("job-1", "test", "Failed job", WorkItemStatus.Failed, 25,
            "Job did not finish", DateTimeOffset.UnixEpoch, [], []);
        var other = failed with { Id = "job-2", Title = "Other job", Status = WorkItemStatus.Completed };
        var paneContext = new PaneViewContext([other, failed], null, default, default);
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, manager.Compose(paneContext))
            .Add(component => component.DefaultTabId, "today"));

        await shell.Find("button[aria-label='View Failed job in Queue']").ClickAsync(new MouseEventArgs());

        Assert.Equal("Queue", shell.Find("nav[aria-label='Settings navigation'] [aria-current=page]").TextContent.Trim());
        Assert.EndsWith("/?pane=queue", context.Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Equal("Failed job", shell.Find(".job-row[aria-current=true] .job-row__title").TextContent);
        Assert.Equal("Job did not finish", shell.Find(".job-detail__message").TextContent);

        await shell.FindAll(".job-row")[0].ClickAsync(new MouseEventArgs());
        shell.Render(parameters => parameters.Add(component => component.Tabs,
            manager.Compose(paneContext with { WorkItems = [other, failed with { Message = "New status" }] })));
        Assert.Equal("Other job", shell.Find(".pane-detail h3").TextContent);
    }

    [Fact]
    public async Task QueueInvokesCancelWithTheSelectedJobFromALegacyDestination()
    {
        await using var context = new BunitContext();
        context.Services.AddPaneViews();
        var manager = context.Services.GetRequiredService<PaneViewManager>();
        var workItem = new WorkItemProgress(
            "job-1",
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
        var tab = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, manager.Compose(paneContext))
            .Add(component => component.DefaultTabId, "workstreams")
            .Add(component => component.WorkItems, paneContext.WorkItems));

        Assert.Equal("Queue", tab.Find("main h2").TextContent.Trim());
        Assert.Contains("Test job", tab.Markup);
        await tab.Find(".job-row").ClickAsync(new MouseEventArgs());
        await tab.FindAll(".pane-detail__actions button")
            .Single(button => button.TextContent.Trim() == "Cancel")
            .ClickAsync(new MouseEventArgs());

        Assert.Same(workItem, cancelled);
    }
}
