using Bunit;
using Microsoft.AspNetCore.Components;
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
    public async Task ComposesMetricsBacklogAttentionAndFirstThreeRecommendations()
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

        var rendered = Render(ui, items);

        Assert.Equal("1 needs attention", rendered.Find("[role=toolbar] .pane-command-bar__badge").TextContent);
        Assert.Equal(
            [("queued", "Queued", "2", "Waiting to run"), ("running", "Running", "1", "Active now"),
             ("attention", "Needs attention", "1", "Failed or needs reconnecting"), ("completed", "Completed", "1", "Recent jobs")],
            rendered.FindAll(".summary-card").Select(card => (
                card.ClassList.Last(),
                card.QuerySelector(".label")!.TextContent,
                card.QuerySelector("strong")!.TextContent,
                card.QuerySelector("small")!.TextContent)).ToArray());
        Assert.Equal("50", rendered.Find("[role=meter]").GetAttribute("aria-valuenow"));
        Assert.Equal("50%", rendered.Find(".backlog-value").TextContent);
        Assert.Equal(["Job f1"], rendered.FindAll(".attention-item strong").Select(title => title.TextContent).ToArray());
        Assert.Equal(["First", "Second", "Third"], rendered.FindAll(".action-title").Select(title => title.TextContent).ToArray());
        Assert.Equal(["From Job q1", "From Job q1", "From Job r1"], rendered.FindAll(".action-source").Select(source => source.TextContent).ToArray());
    }

    [Fact]
    public async Task ClampsBacklogAndShowsEmptyStatesWithoutWork()
    {
        await using var ui = new BunitContext();
        var queued = Enumerable.Range(0, 6).Select(i => Job($"q{i}", WorkItemStatus.Queued)).ToArray();

        var busy = Render(ui, queued);
        Assert.Equal("100%", busy.Find(".backlog-value").TextContent);

        var empty = Render(ui, []);
        Assert.All(empty.FindAll(".summary-card strong"), value => Assert.Equal("0", value.TextContent));
        Assert.Equal("0%", empty.Find(".backlog-value").TextContent);
        Assert.Empty(empty.FindAll(".pane-command-bar__badge"));
        Assert.NotNull(empty.Find("[data-state=no-attention]"));
        Assert.NotNull(empty.Find("[data-state=no-recommendations]"));
    }

    [Fact]
    public async Task RetryIsOfferedOnlyForReplaySafeAttentionJobsAndInvokesTheContextCallback()
    {
        await using var ui = new BunitContext();
        var retried = new List<string>();
        var context = new PaneViewContext(
            [Job("f1", WorkItemStatus.Failed) with { ReplaySafe = true }, Job("x1", WorkItemStatus.Reconnect), Job("r1", WorkItemStatus.Running)],
            null,
            default,
            EventCallback.Factory.Create<WorkItemProgress>(new object(), item => retried.Add(item.Id)));

        var rendered = ui.Render<OverviewTab>(parameters => parameters.Add(tab => tab.Context, context));

        Assert.Equal("2 need attention", rendered.Find(".pane-command-bar__badge").TextContent);
        Assert.Equal(["Failed", "Reconnect"], rendered.FindAll(".attention-item .status-chip").Select(chip => chip.TextContent).ToArray());
        await rendered.Find(".attention-item button").ClickAsync(new());
        Assert.Single(rendered.FindAll(".attention-item button"));
        Assert.Equal(["f1"], retried);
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
        Assert.Equal("Review", rendered.Find(".action-title").TextContent);
    }

    private static IRenderedComponent<OverviewTab> Render(BunitContext ui, WorkItemProgress[] items) =>
        ui.Render<OverviewTab>(parameters => parameters.Add(tab => tab.Context, new PaneViewContext(items, null, default, default)));

    internal static WorkItemProgress Job(string id, WorkItemStatus status, params string[] recommendations) =>
        new(id, "test", $"Job {id}", status, 0, "", DateTimeOffset.UnixEpoch, [],
            recommendations.Select((title, index) => new RecommendationItem($"{id}-{index}", title, "")).ToArray());
}
