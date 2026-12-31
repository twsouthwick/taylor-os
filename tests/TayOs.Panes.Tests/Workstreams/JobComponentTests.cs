using Bunit;
using Microsoft.AspNetCore.Components;
using TayOs.Accounts;
using TayOs.Components.Panes.Workstreams;
using TayOs.Models;
using Xunit;
using static TayOs.Panes.Tests.Workstreams.TasksTabTests;

namespace TayOs.Panes.Tests.Workstreams;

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

        var select = EventCallback.Factory.Create<WorkItemProgress>(this, item => picked = item);
        var list = ui.Render<JobList>(parameters => parameters.Add(l => l.Model, new JobListData(items, "b", select)));

        Assert.Equal("Jobs", list.Find("[role=list]").GetAttribute("aria-label"));
        Assert.Equal(2, list.FindAll("[role=listitem] .job-row").Count);
        Assert.Equal(new string?[] { null, "true" }, list.FindAll(".job-row").Select(row => row.GetAttribute("aria-current")).ToArray());
        await list.FindAll(".job-row")[0].ClickAsync(new());
        Assert.Equal("a", picked?.Id);
    }

    [Fact]
    public async Task RailListsEveryFilterWithCounts()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var rail = RenderRail(ui, _ => { });

        // Assert
        Assert.Equal<string?>(["2", "1", "1", "0"], rail.RailItems().Select(item => item.RailCount()));
        Assert.Equal("Active", rail.SelectedRailItem().RailText());
    }

    [Fact]
    public async Task ChoosingAFilterInTheRailReportsIt()
    {
        // Arrange
        await using var ui = new BunitContext();
        JobFilter? chosen = null;
        var rail = RenderRail(ui, filter => chosen = filter);

        // Act
        await rail.RailItems()[2].ClickAsync(new());

        // Assert
        Assert.Equal(JobFilter.Attention, chosen);
    }

    [Fact]
    public async Task DetailOmitsTheActionsToolbarWhenNoActionIsAllowed()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var detail = ui.Render<JobDetail>(parameters => parameters.Add(d => d.Model,
            new JobDetailData(Job("c", WorkItemStatus.Completed), default, default, null)));

        // Assert
        Assert.Equal("Job c", detail.Find("h3").TextContent);
        Assert.Equal("Completed", detail.Find("header .status-chip").TextContent);
        Assert.Empty(detail.FindAll("[role=toolbar]"));
        Assert.Empty(detail.FindAll(".job-detail__steps, [aria-label=Summaries], [aria-label=Recommendations]"));
    }

    [Fact]
    public async Task DetailShowsAStoredSourceNameWithQuotesAndMarkupAsPlainText()
    {
        // Arrange
        await using var ui = new BunitContext();
        var message = AccountProviderFailureDetail.MissingSource("list-1").Describe("<b onclick=\"x()\">\"Shop\" & co</b>");
        var job = Job("f", WorkItemStatus.Failed) with { Message = message };

        // Act
        var detail = ui.Render<JobDetail>(parameters => parameters.Add(d => d.Model, new JobDetailData(job, default, default, null)));

        // Assert
        Assert.Equal(message, detail.Find(".job-detail__message").TextContent);
        Assert.Empty(detail.FindAll(".job-detail__message b"));
    }

    [Fact]
    public async Task DetailAsksForASelectionWhenNoJobIsSelected()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var detail = ui.Render<JobDetail>(parameters => parameters.Add(d => d.Model, new JobDetailData(null, default, default, null)));

        // Assert
        Assert.NotNull(detail.Find("[data-state=no-selection]"));
    }

    private static IRenderedComponent<JobRail> RenderRail(BunitContext ui, Action<JobFilter> chosen) =>
        ui.Render<JobRail>(parameters => parameters.Add(r => r.Model,
            new JobRailData([Job("q", WorkItemStatus.Queued), Job("f", WorkItemStatus.Failed)], JobFilter.Active,
                EventCallback.Factory.Create(new object(), chosen))));

}
