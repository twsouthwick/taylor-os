using Bunit;
using TayOs.Components.Panes.Overview;
using TayOs.Models;
using Xunit;
using static TayOs.Panes.Tests.Overview.OverviewTabTests;

namespace TayOs.Panes.Tests.Overview;

[Trait("Category", "Unit")]
public sealed class OverviewComponentTests
{
    [Fact]
    public void SummaryCountsAttentionJobsAndKeepsEachRecommendationsSource()
    {
        var summary = OverviewSummary.From(
        [
            Job("a", WorkItemStatus.Failed, "One"),
            Job("b", WorkItemStatus.Reconnect),
            Job("c", WorkItemStatus.Cancelled, "Two"),
        ]);

        Assert.Equal(["a", "b"], summary.Attention.Select(item => item.Id).ToArray());
        Assert.Equal(2, summary.Metrics.Single(metric => metric.Status == "attention").Value);
        Assert.Equal(0, summary.BacklogPercent);
        Assert.Equal([("One", "a"), ("Two", "c")], summary.Recommendations.Select(entry => (entry.Item.Title, entry.Source.Id)).ToArray());
    }

    [Fact]
    public async Task MetricRendersItsLabelValueDetailAndStatusClass()
    {
        await using var ui = new BunitContext();

        var card = ui.Render<OverviewMetric>(parameters => parameters.Add(m => m.Metric, new OverviewMetricData("Queued", 4, "Waiting", "queued")));

        Assert.Equal(["summary-card", "queued"], card.Find("article").ClassList.ToArray());
        Assert.Equal(("Queued", "4", "Waiting"), (card.Find(".label").TextContent, card.Find("strong").TextContent, card.Find("small").TextContent));
    }

    [Fact]
    public async Task BacklogMeterExposesItsValue()
    {
        await using var ui = new BunitContext();

        var meter = ui.Render<BacklogMeter>(parameters => parameters.Add(m => m.Percent, 75));

        var root = meter.Find("[role=meter]");
        Assert.Equal(("Queue backlog", "75", "0", "100"), (root.GetAttribute("aria-label"), root.GetAttribute("aria-valuenow"),
            root.GetAttribute("aria-valuemin"), root.GetAttribute("aria-valuemax")));
        Assert.Equal("width: 75%", meter.Find(".backlog-bar span").GetAttribute("style"));
    }

    [Fact]
    public async Task RecommendationListOmitsEmptyDescriptions()
    {
        await using var ui = new BunitContext();
        var source = Job("s", WorkItemStatus.Completed);

        var list = ui.Render<RecommendationList>(parameters => parameters.Add(l => l.Items,
        [
            new SourcedRecommendation(new RecommendationItem("1", "Archive", "5 newsletters"), source),
            new SourcedRecommendation(new RecommendationItem("2", "Reply", " "), source),
        ]));

        Assert.Equal(["5 newsletters"], list.FindAll(".action-description").Select(d => d.TextContent).ToArray());
        Assert.Equal(2, list.FindAll(".action-source").Count);
    }
}
