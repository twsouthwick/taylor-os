using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Overview;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Overview.Tests;

[Trait("Category", "Unit")]
public sealed class OverviewTabTests
{
    [Fact]
    public async Task RendersSummaryBacklogAndFirstThreeRecommendationsFromSuppliedWorkItems()
    {
        await using var ui = new BunitContext();
        WorkItemProgress[] items =
        [
            Job("q1", WorkItemStatus.Queued, "First", "Second"),
            Job("q2", WorkItemStatus.Queued),
            Job("r1", WorkItemStatus.Running, "Third", "Fourth"),
            Job("c1", WorkItemStatus.Completed),
            Job("f1", WorkItemStatus.Failed),
        ];

        var rendered = ui.Render<OverviewTab>(parameters => parameters
            .Add(tab => tab.Context, new PaneViewContext(items, null, default, default)));

        Assert.Equal(
            [("queued", "Queued", "2", "Waiting to run"), ("running", "Running", "1", "Active now"), ("completed", "Completed", "1", "Recent jobs")],
            rendered.FindAll(".summary-card").Select(card => (
                card.ClassList.Last(),
                card.QuerySelector(".label")!.TextContent,
                card.QuerySelector("strong")!.TextContent,
                card.QuerySelector("small")!.TextContent)).ToArray());
        Assert.Equal("Queue backlog", rendered.Find(".status-list li span").TextContent);
        Assert.Equal("50%", rendered.Find(".status-list li strong").TextContent);
        Assert.Equal(["First", "Second", "Third"], rendered.FindAll(".action-list li").Select(li => li.TextContent).ToArray());
    }

    [Fact]
    public async Task ClampsBacklogAndRendersNoRecommendationsWithoutWork()
    {
        await using var ui = new BunitContext();
        var queued = Enumerable.Range(0, 6).Select(i => Job($"q{i}", WorkItemStatus.Queued)).ToArray();

        var busy = ui.Render<OverviewTab>(parameters => parameters
            .Add(tab => tab.Context, new PaneViewContext(queued, null, default, default)));
        Assert.Equal("100%", busy.Find(".status-list li strong").TextContent);

        var empty = ui.Render<OverviewTab>(parameters => parameters
            .Add(tab => tab.Context, new PaneViewContext([], null, default, default)));
        Assert.All(empty.FindAll(".summary-card strong"), value => Assert.Equal("0", value.TextContent));
        Assert.Equal("0%", empty.Find(".status-list li strong").TextContent);
        Assert.Empty(empty.FindAll(".action-list li"));
    }

    [Fact]
    public async Task DescriptorRegistersTheOverviewTabAndRendersItThroughTheSharedManager()
    {
        await using var ui = new BunitContext();
        ui.Services.AddPaneView<OverviewPaneView>();

        var tab = Assert.Single(ui.Services.GetRequiredService<PaneViewManager>()
            .Compose(new PaneViewContext([Job("r1", WorkItemStatus.Running, "Review")], null, default, default)));

        Assert.Equal(("overview", "Overview", "◈"), (tab.Id, tab.Title, tab.Icon));
        var rendered = ui.Render(tab.Content);
        Assert.Equal("Review", rendered.Find(".action-list li").TextContent);
    }

    private static WorkItemProgress Job(string id, WorkItemStatus status, params string[] recommendations) =>
        new(id, "test", $"Job {id}", status, 0, "", DateTimeOffset.UnixEpoch, [],
            recommendations.Select((title, index) => new RecommendationItem($"{id}-{index}", title, "")).ToArray());
}
