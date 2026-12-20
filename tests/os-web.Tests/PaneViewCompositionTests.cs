using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PaneViewCompositionTests
{
    [Fact]
    public async Task DashboardNavigationMarksOnlyTheDisplayedPaneCurrent()
    {
        await using var context = new BunitContext();
        DashboardTab[] tabs =
        [
            new() { Id = "today", Title = "Today", Icon = "", Content = builder => builder.AddContent(0, "Agenda") },
            new() { Id = "mail", Title = "Mail", Icon = "", Content = builder => builder.AddContent(0, "Inbox") }
        ];
        var shell = context.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, tabs)
            .Add(component => component.DefaultTabId, "today"));

        Assert.Equal("Today", shell.Find("nav [aria-current=true]").TextContent.Trim());

        await shell.FindAll("nav button")[1].ClickAsync(new MouseEventArgs());

        Assert.Equal("Mail", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("Inbox", shell.Find("main").TextContent.Trim());
    }

    [Fact]
    public async Task PaneNavigationPreservesSectionsAndResolvesTheLegacyOverviewAlias()
    {
        await using var context = new BunitContext();
        var view = new NavigationTestPaneView();
        DashboardTab[] tabs =
        [
            new() { Id = "today", Title = "Today", Icon = "", Content = view.Render(new([], null, default, default)) },
            new() { Id = "mail", Title = "Mail", Icon = "", Content = view.Render(new([], null, default, default)) }
        ];
        var shell = context.Render<DashboardShell>(p => p.Add(c => c.Tabs, tabs).Add(c => c.DefaultTabId, "today"));

        await shell.Find("main button").ClickAsync(new MouseEventArgs());

        Assert.Equal("Mail", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("mail:briefing:work", shell.Find("main output").TextContent);

        await shell.Find("main button").ClickAsync(new MouseEventArgs());

        Assert.Equal("Today", shell.Find("nav [aria-current=true]").TextContent.Trim());
        Assert.Equal("today:status:work", shell.Find("main output").TextContent);
    }

    private sealed class NavigationTestPaneView : PaneView<NavigationTestPane>
    {
        public override string Id => "navigation-test";
        public override string Title => "Navigation test";
        public override string Icon => "";
    }

    private sealed class NavigationTestPane : PaneComponent
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "onclick", EventCallback.Factory.Create(this, () =>
                Navigation!.Navigate.InvokeAsync(Navigation.Current.PaneId == "mail"
                    ? new PaneDestination("overview", "status", "work")
                    : PaneDestination.MailBriefing("work"))));
            builder.AddContent(2, "Navigate");
            builder.CloseElement();
            builder.OpenElement(3, "output");
            builder.AddContent(4, $"{Navigation?.Current.PaneId}:{Navigation?.Current.Section}:{Navigation?.Current.Account}");
            builder.CloseElement();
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
