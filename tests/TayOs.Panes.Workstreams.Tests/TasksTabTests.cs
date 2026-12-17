using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Workstreams;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Workstreams.Tests;

[Trait("Category", "Unit")]
public sealed class TasksTabTests
{
    [Fact]
    public async Task RendersEachJobStateWithItsProgressAndOnlyTheActionsItAllows()
    {
        await using var ui = new BunitContext();
        WorkItemProgress[] items =
        [
            Job("queued", WorkItemStatus.Queued),
            Job("running", WorkItemStatus.Running, percent: 40) with { CancelRequested = true },
            Job("done", WorkItemStatus.Completed, percent: 100) with { SuccessfulSteps = 3, FailedSteps = 1 },
            Job("failed", WorkItemStatus.Failed) with { ReplaySafe = true },
            Job("unsafe", WorkItemStatus.Failed),
            Job("reconnect", WorkItemStatus.Reconnect) with { ReplaySafe = true },
        ];

        var rendered = ui.Render<TasksTab>(parameters => parameters
            .Add(tab => tab.Context, new PaneViewContext(items, null, default, default)));

        Assert.Equal("2 in flight", rendered.Find(".list-header .pill").TextContent);
        Assert.Equal(
            [
                ("Job queued", "Queued", new[] { "Cancel" }),
                ("Job running", "Running", Array.Empty<string>()),
                ("Job done", "Completed", Array.Empty<string>()),
                ("Job failed", "Failed", new[] { "Retry" }),
                ("Job unsafe", "Failed", Array.Empty<string>()),
                ("Job reconnect", "Reconnect", new[] { "Retry" }),
            ],
            rendered.FindAll(".detail-list > li").Select(li => (
                li.QuerySelector("strong")!.TextContent,
                li.Children.Last().TextContent,
                li.QuerySelectorAll("button").Select(button => button.TextContent).ToArray())).ToArray(),
            new TupleComparer());

        var running = Lines(rendered, 1);
        Assert.Contains("test · 40% complete", running);
        var done = Lines(rendered, 2);
        Assert.Contains("test · 100% complete", done);
        Assert.Contains("3 succeeded · 1 failed", done);
        Assert.DoesNotContain(Lines(rendered, 0), line => line.Contains("succeeded"));
    }

    [Fact]
    public async Task RendersSummariesAndRecommendations()
    {
        await using var ui = new BunitContext();
        var item = Job("r1", WorkItemStatus.Running) with
        {
            Summaries = [new TabSummary("s1", "Inbox", "12 messages synced")],
            Recommendations = [new RecommendationItem("rec1", "Archive", "5 newsletters")],
        };

        var rendered = ui.Render<TasksTab>(parameters => parameters
            .Add(tab => tab.Context, new PaneViewContext([item], null, default, default)));

        var lines = Lines(rendered, 0);
        Assert.Contains("Message r1", lines);
        Assert.Contains("12 messages synced", lines);
        Assert.Contains("Archive: 5 newsletters", lines);
    }

    [Fact]
    public async Task CancelAndRetryInvokeTheSuppliedCallbacksWithTheirJob()
    {
        await using var ui = new BunitContext();
        var cancelled = new List<string>();
        var retried = new List<string>();
        var receiver = new object();
        var context = new PaneViewContext(
            [Job("q1", WorkItemStatus.Queued), Job("f1", WorkItemStatus.Failed) with { ReplaySafe = true }],
            null,
            EventCallback.Factory.Create<WorkItemProgress>(receiver, item => cancelled.Add(item.Id)),
            EventCallback.Factory.Create<WorkItemProgress>(receiver, item => retried.Add(item.Id)));

        var rendered = ui.Render<TasksTab>(parameters => parameters.Add(tab => tab.Context, context));
        await rendered.FindAll("button").Single(button => button.TextContent == "Cancel").ClickAsync(new());
        await rendered.FindAll("button").Single(button => button.TextContent == "Retry").ClickAsync(new());

        Assert.Equal(["q1"], cancelled);
        Assert.Equal(["f1"], retried);
    }

    [Fact]
    public async Task RendersAnEmptyListWithoutJobs()
    {
        await using var ui = new BunitContext();

        var rendered = ui.Render<TasksTab>(parameters => parameters
            .Add(tab => tab.Context, new PaneViewContext([], null, default, default)));

        Assert.Equal("0 in flight", rendered.Find(".list-header .pill").TextContent);
        Assert.Empty(rendered.FindAll(".detail-list > li"));
    }

    [Fact]
    public async Task DescriptorRegistersTheWorkstreamsTabAndRendersItThroughTheSharedManager()
    {
        await using var ui = new BunitContext();
        ui.Services.AddPaneView<TasksPaneView>();

        var tab = Assert.Single(ui.Services.GetRequiredService<PaneViewManager>()
            .Compose(new PaneViewContext([Job("r1", WorkItemStatus.Running)], null, default, default)));

        Assert.Equal(("workstreams", "Workstreams", "✓"), (tab.Id, tab.Title, tab.Icon));
        var rendered = ui.Render(tab.Content);
        Assert.Equal("Job r1", rendered.Find(".detail-card strong").TextContent);
    }

    private static string[] Lines(IRenderedComponent<TasksTab> rendered, int index) =>
        rendered.FindAll(".detail-list > li")[index].QuerySelectorAll(".detail-card > span").Select(span => span.TextContent).ToArray();

    private static WorkItemProgress Job(string id, WorkItemStatus status, int percent = 0) =>
        new(id, "test", $"Job {id}", status, percent, $"Message {id}", DateTimeOffset.UnixEpoch, [], []);

    private sealed class TupleComparer : IEqualityComparer<(string, string, string[])>
    {
        public bool Equals((string, string, string[]) x, (string, string, string[]) y) =>
            x.Item1 == y.Item1 && x.Item2 == y.Item2 && x.Item3.SequenceEqual(y.Item3);

        public int GetHashCode((string, string, string[]) obj) => HashCode.Combine(obj.Item1, obj.Item2);
    }
}
