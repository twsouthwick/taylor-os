using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Models;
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
    public async Task WorkstreamsPaneRendersAndInvokesCancelWithTheSelectedJob()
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

        Assert.Contains("Test job", tab.Markup);
        await tab.Find(".job-row").ClickAsync(new MouseEventArgs());
        await tab.FindAll(".pane-detail__actions button")
            .Single(button => button.TextContent.Trim() == "Cancel")
            .ClickAsync(new MouseEventArgs());

        Assert.Same(workItem, cancelled);
    }
}
