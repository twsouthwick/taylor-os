using Bunit;
using TayOs.Components.Panes.Workstreams;
using TayOs.Models;
using Xunit;
using static TayOs.Panes.Workstreams.Tests.TasksTabTests;

namespace TayOs.Panes.Workstreams.Tests;

[Trait("Category", "Unit")]
public sealed class JobComponentTests
{
    [Theory]
    [InlineData(WorkItemStatus.Queued, true, false, false, false)]
    [InlineData(WorkItemStatus.Running, true, false, false, false)]
    [InlineData(WorkItemStatus.Failed, false, true, false, true)]
    [InlineData(WorkItemStatus.Reconnect, false, true, false, true)]
    [InlineData(WorkItemStatus.Completed, false, false, true, true)]
    [InlineData(WorkItemStatus.Cancelled, false, false, true, true)]
    public void FiltersMatchByStatus(WorkItemStatus status, bool active, bool attention, bool finished, bool terminal)
    {
        var job = Job("j", status);
        Assert.Equal(terminal, job.IsTerminal);
        Assert.True(JobFilter.All.Matches(job));
        Assert.Equal(active, JobFilter.Active.Matches(job));
        Assert.Equal(attention, JobFilter.Attention.Matches(job));
        Assert.Equal(finished, JobFilter.Finished.Matches(job));
    }

    [Fact]
    public async Task RowIsOneSelectableButtonWithStatusAndClampedProgress()
    {
        await using var ui = new BunitContext();
        var selected = 0;

        var row = ui.Render<JobRow>(parameters => parameters
            .Add(r => r.Item, Job("r", WorkItemStatus.Running, percent: 140))
            .Add(r => r.Selected, true)
            .Add(r => r.OnSelected, () => selected++));

        var button = row.Find("button.job-row");
        Assert.Equal("true", button.GetAttribute("aria-current"));
        Assert.Equal("Job r", row.Find(".job-row__title").TextContent);
        Assert.Equal(["status-chip", "status-chip--accent"], row.Find(".status-chip").ClassList.ToArray());
        Assert.Equal("width: 100%", row.Find(".job-row__progress span").GetAttribute("style"));
        Assert.Single(row.FindAll("button"));
        await button.ClickAsync(new());
        Assert.Equal(1, selected);
    }

    [Fact]
    public async Task ListVirtualizesRowsAndReportsTheSelectedJob()
    {
        await using var ui = new BunitContext();
        WorkItemProgress? picked = null;
        WorkItemProgress[] items = [Job("a", WorkItemStatus.Queued), Job("b", WorkItemStatus.Running)];

        var list = ui.Render<JobList>(parameters => parameters
            .Add(l => l.Items, items)
            .Add(l => l.SelectedId, "b")
            .Add(l => l.OnSelected, item => picked = item));

        Assert.Equal("Jobs", list.Find("[role=list]").GetAttribute("aria-label"));
        Assert.Equal(2, list.FindAll("[role=listitem] .job-row").Count);
        Assert.Equal(new string?[] { null, "true" }, list.FindAll(".job-row").Select(row => row.GetAttribute("aria-current")).ToArray());
        await list.FindAll(".job-row")[0].ClickAsync(new());
        Assert.Equal("a", picked?.Id);

        var empty = ui.Render<JobList>(parameters => parameters.Add(l => l.Items, []).Add(l => l.EmptyText, "Nothing here."));
        Assert.Equal("Nothing here.", empty.Find("[data-state=no-jobs]").TextContent.Trim());
    }

    [Fact]
    public async Task RailListsEveryFilterWithCountsAndReportsChanges()
    {
        await using var ui = new BunitContext();
        JobFilter? chosen = null;

        var rail = ui.Render<JobRail>(parameters => parameters
            .Add(r => r.Items, [Job("q", WorkItemStatus.Queued), Job("f", WorkItemStatus.Failed)])
            .Add(r => r.Filter, JobFilter.Active)
            .Add(r => r.FilterChanged, filter => chosen = filter));

        Assert.Equal(["2", "1", "1", "0"], rail.FindAll(".pane-rail-item__count").Select(count => count.TextContent).ToArray());
        Assert.Equal("Active", rail.Find("[aria-current=page] .pane-rail-item__text").TextContent);
        await rail.FindAll(".pane-rail-item")[2].ClickAsync(new());
        Assert.Equal(JobFilter.Attention, chosen);
    }

    [Fact]
    public async Task DetailOmitsTheActionsToolbarWhenNoActionIsAllowed()
    {
        await using var ui = new BunitContext();

        var detail = ui.Render<JobDetail>(parameters => parameters.Add(d => d.Item, Job("c", WorkItemStatus.Completed)));

        Assert.Equal("Job c", detail.Find("h3").TextContent);
        Assert.Equal("Completed", detail.Find(".pane-detail__meta .status-chip").TextContent);
        Assert.Empty(detail.FindAll(".pane-detail__actions"));
        Assert.Empty(detail.FindAll(".job-detail__steps, [aria-label=Summaries], [aria-label=Recommendations]"));

        var none = ui.Render<JobDetail>();
        Assert.NotNull(none.Find("[data-state=no-selection]"));
    }
}
