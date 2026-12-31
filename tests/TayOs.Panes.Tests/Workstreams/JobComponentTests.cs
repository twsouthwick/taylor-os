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
    [InlineData(WorkItemStatus.Queued, JobFilter.Active)]
    [InlineData(WorkItemStatus.Running, JobFilter.Active)]
    [InlineData(WorkItemStatus.Failed, JobFilter.Attention)]
    [InlineData(WorkItemStatus.Reconnect, JobFilter.Attention)]
    [InlineData(WorkItemStatus.Completed, JobFilter.Finished)]
    [InlineData(WorkItemStatus.Cancelled, JobFilter.Finished)]
    public void FiltersMatchByStatus(WorkItemStatus status, JobFilter matchingFilter)
    {
        // Arrange
        var job = Job("j", status);
        JobFilter[] filters = [JobFilter.All, JobFilter.Active, JobFilter.Attention, JobFilter.Finished];

        // Act
        var matches = filters.Where(filter => filter.Matches(job)).ToArray();

        // Assert
        Assert.Equal([JobFilter.All, matchingFilter], matches);
    }

    [Theory]
    [InlineData(WorkItemStatus.Queued, false)]
    [InlineData(WorkItemStatus.Running, false)]
    [InlineData(WorkItemStatus.Failed, true)]
    [InlineData(WorkItemStatus.Reconnect, true)]
    [InlineData(WorkItemStatus.Completed, true)]
    [InlineData(WorkItemStatus.Cancelled, true)]
    public void TheJobStatusDeterminesWhetherTheJobIsTerminal(WorkItemStatus status, bool expected)
    {
        // Arrange
        var job = Job("j", status);

        // Act
        var terminal = job.IsTerminal;

        // Assert
        Assert.Equal(expected, terminal);
    }

    [Fact]
    public async Task RowIsOneSelectableButtonWithStatusAndClampedProgress()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var row = RenderRow(ui, () => { });

        // Assert
        var button = row.Find("button.job-row");
        Assert.Equal("true", button.GetAttribute("aria-current"));
        Assert.Equal("Job r", row.Find(".job-row__title").TextContent);
        Assert.Equal(["status-chip", "status-chip--accent"], row.Find(".status-chip").ClassList.ToArray());
        Assert.Equal("width: 100%", row.Find(".job-row__progress span").GetAttribute("style"));
        Assert.Single(row.FindAll("button"));
    }

    [Fact]
    public async Task ClickingAJobRowReportsOneSelection()
    {
        // Arrange
        await using var ui = new BunitContext();
        var selected = 0;
        var row = RenderRow(ui, () => selected++);

        // Act
        await row.Find("button.job-row").ClickAsync(new());

        // Assert
        Assert.Equal(1, selected);
    }

    [Fact]
    public async Task ListVirtualizesRowsAndMarksTheSelectedJob()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var list = RenderList(ui, _ => { });

        // Assert
        Assert.Equal("Jobs", list.Find("[role=list]").GetAttribute("aria-label"));
        Assert.Equal(2, list.FindAll("[role=listitem] .job-row").Count);
        Assert.Equal(new string?[] { null, "true" }, list.FindAll(".job-row").Select(row => row.GetAttribute("aria-current")).ToArray());
    }

    [Fact]
    public async Task ClickingAJobInTheListReportsThatJob()
    {
        // Arrange
        await using var ui = new BunitContext();
        WorkItemProgress? picked = null;
        var list = RenderList(ui, item => picked = item);

        // Act
        await list.FindAll(".job-row")[0].ClickAsync(new());

        // Assert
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

    private static IRenderedComponent<JobRow> RenderRow(BunitContext ui, Action selected) =>
        ui.Render<JobRow>(parameters => parameters
            .Add(r => r.Item, Job("r", WorkItemStatus.Running, percent: 140))
            .Add(r => r.Selected, true)
            .Add(r => r.OnSelected, selected));

    private IRenderedComponent<JobList> RenderList(BunitContext ui, Action<WorkItemProgress> picked)
    {
        WorkItemProgress[] items = [Job("a", WorkItemStatus.Queued), Job("b", WorkItemStatus.Running)];
        var select = EventCallback.Factory.Create<WorkItemProgress>(this, picked);
        return ui.Render<JobList>(parameters => parameters.Add(l => l.Model, new JobListData(items, "b", select)));
    }

    private static IRenderedComponent<JobRail> RenderRail(BunitContext ui, Action<JobFilter> chosen) =>
        ui.Render<JobRail>(parameters => parameters.Add(r => r.Model,
            new JobRailData([Job("q", WorkItemStatus.Queued), Job("f", WorkItemStatus.Failed)], JobFilter.Active,
                EventCallback.Factory.Create(new object(), chosen))));

}
