using Bunit;
using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes.Layout;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class LayoutPrimitiveTests
{
    [Fact]
    public async Task RefreshButtonNamesItsActionAndReportsClicks()
    {
        // Arrange
        await using var ui = new BunitContext();
        var clicks = 0;
        var button = ui.Render<PaneRefreshButton>(parameters => parameters
            .Add(b => b.Label, "Refresh digest")
            .Add(b => b.OnClick, EventCallback.Factory.Create(this, () => clicks++)));
        var element = button.Find("button.pane-refresh");

        // Act
        await element.ClickAsync(new());

        // Assert
        element = button.Find("button.pane-refresh");
        Assert.Equal("Refresh digest", element.GetAttribute("aria-label"));
        Assert.Equal("Refresh digest", element.GetAttribute("title"));
        Assert.False(element.HasAttribute("aria-busy"));
        Assert.Equal(1, clicks);
    }

    [Fact]
    public async Task RefreshButtonNamesItsActionAndIgnoresClicksWhileBusy()
    {
        // Arrange
        await using var ui = new BunitContext();
        var clicks = 0;
        var button = ui.Render<PaneRefreshButton>(parameters => parameters
            .Add(b => b.Label, "Refresh digest")
            .Add(b => b.OnClick, EventCallback.Factory.Create(this, () => clicks++))
            .Add(b => b.Busy, true)
            .Add(b => b.Tooltip, "Running: Generating digest."));
        var element = button.Find("button");

        // Act
        await element.ClickAsync(new());

        // Assert
        element = button.Find("button");
        Assert.Equal("true", element.GetAttribute("aria-busy"));
        Assert.Equal("Running: Generating digest.", element.GetAttribute("title"));
        Assert.True(element.HasAttribute("disabled"));
        Assert.Equal(0, clicks);
    }

    [Fact]
    public async Task LayoutRendersOnlyTheSuppliedSlotsAndNamesItsColumns()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var full = ui.Render<PaneLayout>(parameters => parameters
            .Add(layout => layout.Label, "Jobs")
            .Add(layout => layout.CommandBar, (RenderFragment)(b => b.AddContent(0, "bar")))
            .Add(layout => layout.Rail, (RenderFragment)(b => b.AddContent(0, "rail")))
            .Add(layout => layout.Detail, (RenderFragment)(b => b.AddContent(0, "detail")))
            .AddChildContent("main"));

        // Assert
        var section = full.Find("section");
        Assert.Equal("Jobs", section.GetAttribute("aria-label"));
        Assert.Equal(["pane-layout", "pane-layout--rail", "pane-layout--detail"], section.ClassList.ToArray());
        Assert.Equal(["bar", "rail", "main", "detail"], full.Find(".pane-layout__grid").Children
            .Select(child => child.ClassList[0]["pane-layout__".Length..]).ToArray());
    }

    [Fact]
    public async Task LayoutWithOnlyMainContentRendersASingleSlot()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var mainOnly = ui.Render<PaneLayout>(parameters => parameters.AddChildContent("main"));

        // Assert
        Assert.Equal(["pane-layout"], mainOnly.Find("section").ClassList.ToArray());
        Assert.Single(mainOnly.Find(".pane-layout__grid").Children);
    }

    [Fact]
    public async Task LayoutKeepsCustomClassesAndAttributes()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var custom = ui.Render<PaneLayout>(parameters => parameters
            .Add(layout => layout.Rail, (RenderFragment)(b => b.AddContent(0, "rail")))
            .AddUnmatched("class", "jobs-pane")
            .AddUnmatched("data-pane", "jobs"));

        // Assert
        Assert.Equal(["pane-layout", "pane-layout--rail", "jobs-pane"], custom.Find("section").ClassList.ToArray());
        Assert.Equal("jobs", custom.Find("section").GetAttribute("data-pane"));
    }

    [Theory]
    [InlineData(null, "no-selection", null)]
    [InlineData("loading", "loading", "status")]
    public async Task DetailMarksOnlyTheIdlePlaceholderAsNoSelection(string? emptyState, string expectedState, string? role)
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var detail = emptyState is null
            ? ui.Render<PaneDetail>()
            : ui.Render<PaneDetail>(parameters => parameters
                .Add(detail => detail.EmptyText, "Loading message…")
                .Add(detail => detail.EmptyState, emptyState));

        // Assert
        Assert.Equal(expectedState, detail.Find(".pane-detail__empty").GetAttribute("data-state"));
        Assert.Equal(role, detail.Find(".pane-detail__empty").GetAttribute("role"));
    }

    [Fact]
    public async Task CommandBarIsANamedToolbarWithOptionalBadgeFiltersAndActions()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var bar = ui.Render<PaneCommandBar>(parameters => parameters
            .Add(command => command.Title, "Queue")
            .Add(command => command.Badge, "2 in flight")
            .Add(command => command.Actions, (RenderFragment)(b => b.AddMarkupContent(0, "<button>Refresh</button>")))
            .AddChildContent("<input type=\"search\" />"));

        // Assert
        var toolbar = bar.Find("[role=toolbar]");
        Assert.Equal("Queue", toolbar.GetAttribute("aria-label"));
        Assert.Equal("Queue", bar.Find("h2").TextContent);
        Assert.Equal("2 in flight", bar.Find(".pane-command-bar__badge").TextContent);
        Assert.NotNull(bar.Find(".pane-command-bar__filters input[type=search]"));
        Assert.Equal("Refresh", bar.Find(".pane-command-bar__actions button").TextContent);
    }

    [Fact]
    public async Task CommandBarWithOnlyATitleOmitsBadgeFiltersAndActions()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var plain = ui.Render<PaneCommandBar>(parameters => parameters.Add(command => command.Title, "News"));

        // Assert
        Assert.Empty(plain.FindAll(".pane-command-bar__badge, .pane-command-bar__filters, .pane-command-bar__actions"));
    }

    [Fact]
    public async Task RailItemsMarkTheCurrentViewShowCountsAndReportSelection()
    {
        // Arrange
        await using var ui = new BunitContext();
        var selected = 0;
        var rail = ui.Render<PaneRail>(parameters => parameters
            .Add(nav => nav.Label, "Job filters")
            .Add(nav => nav.Footer, (RenderFragment)(b => b.AddContent(0, "Synced 5 min ago")))
            .AddChildContent<PaneRailSection>(section => section
                .Add(s => s.Title, "Show")
                .AddChildContent<PaneRailItem>(item => item
                    .Add(i => i.Text, "Active")
                    .Add(i => i.Count, 2)
                    .Add(i => i.Selected, true)
                    .Add(i => i.OnSelected, () => selected++))));

        // Act
        await rail.Find(".pane-rail-section__items > li > button").ClickAsync(new());

        // Assert
        Assert.Equal("Job filters", rail.Find("nav").GetAttribute("aria-label"));
        Assert.Equal("Show", rail.Find(".pane-rail-section__title").TextContent);
        Assert.Equal("page", rail.Find(".pane-rail-section__items > li > button").GetAttribute("aria-current"));
        Assert.Equal("2", rail.Find(".pane-rail-item__count").TextContent);
        Assert.Equal("Synced 5 min ago", rail.Find(".pane-rail__footer").TextContent);
        Assert.Equal(1, selected);
    }

    [Fact]
    public async Task RailItemsWithoutSelectionOrCountOmitThem()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var idle = ui.Render<PaneRailItem>(parameters => parameters.Add(i => i.Text, "Completed"));

        // Assert
        Assert.Null(idle.Find("button").GetAttribute("aria-current"));
        Assert.Empty(idle.FindAll(".pane-rail-item__count"));
    }

    [Fact]
    public async Task DetailShowsAPlaceholderUntilAnItemIsSelected()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var empty = ui.Render<PaneDetail>(parameters => parameters.Add(detail => detail.EmptyText, "Select a job."));

        // Assert
        Assert.Equal("Select a job.", empty.Find("[data-state=no-selection]").TextContent);
        Assert.Empty(empty.FindAll("h3"));
    }

    [Fact]
    public async Task DetailShowsTheSelectedItemWithItsMetaActionsAndBody()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var selected = ui.Render<PaneDetail>(parameters => parameters
            .Add(detail => detail.Title, "Refresh Inbox")
            .Add(detail => detail.Meta, (RenderFragment)(b => b.AddContent(0, "Mail")))
            .Add(detail => detail.Actions, (RenderFragment)(b => b.AddMarkupContent(0, "<button>Cancel</button>")))
            .Add(detail => detail.ActionsLabel, "Job actions")
            .AddChildContent("body"));

        // Assert
        Assert.Equal("Job actions", selected.Find(".pane-detail__actions[role=toolbar]").GetAttribute("aria-label"));
        Assert.Equal("Refresh Inbox", selected.Find("article").GetAttribute("aria-label"));
        Assert.Equal("Refresh Inbox", selected.Find("h3").TextContent);
        Assert.Equal("Mail", selected.Find(".pane-detail__meta").TextContent);
        Assert.Equal("Cancel", selected.Find(".pane-detail__actions button").TextContent);
        Assert.Equal("body", selected.Find(".pane-detail__body").TextContent);
        Assert.Empty(selected.FindAll("[data-state=no-selection]"));
    }

    [Theory]
    [InlineData(PaneStateKind.Empty, null)]
    [InlineData(PaneStateKind.Loading, "status")]
    [InlineData(PaneStateKind.Notice, "status")]
    [InlineData(PaneStateKind.Error, "alert")]
    public async Task StateUsesTheRoleForItsKind(PaneStateKind kind, string? role)
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var state = ui.Render<PaneState>(parameters => parameters
            .Add(s => s.Kind, kind)
            .Add(s => s.State, "load-failed")
            .AddChildContent("Couldn't load."));

        // Assert
        var root = state.Find(".pane-state");
        Assert.Equal(role, root.GetAttribute("role"));
        Assert.Equal("load-failed", root.GetAttribute("data-state"));
        Assert.Contains($"pane-state--{kind.ToString().ToLowerInvariant()}", root.ClassList);
        Assert.Equal("Couldn't load.", state.Find("p").TextContent);
        Assert.Empty(state.FindAll("button"));
    }

    [Fact]
    public async Task StateActionInvokesItsCallbackAndCanBeDisabled()
    {
        // Arrange
        await using var ui = new BunitContext();
        var retried = 0;
        var state = ui.Render<PaneState>(parameters => parameters
            .Add(s => s.Kind, PaneStateKind.Error)
            .Add(s => s.ActionText, "Try again")
            .Add(s => s.OnAction, () => retried++));

        // Act
        await state.Find("button").ClickAsync(new());

        // Assert
        Assert.Equal(1, retried);
    }

    [Fact]
    public async Task ADisabledStateActionRendersADisabledButton()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var state = ui.Render<PaneState>(parameters => parameters
            .Add(s => s.Kind, PaneStateKind.Error)
            .Add(s => s.ActionText, "Try again")
            .Add(s => s.OnAction, () => { })
            .Add(s => s.ActionDisabled, true));

        // Assert
        Assert.True(state.Find("button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task CopilotOutputLabelsGeneratedContent()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var output = ui.Render<CopilotOutput>(parameters => parameters
            .Add(copilot => copilot.Meta, (RenderFragment)(b => b.AddContent(0, "Updated 5 min ago")))
            .AddChildContent("<p>Summary</p>"));

        // Assert
        Assert.Equal("Generated by Copilot", output.Find("section").GetAttribute("aria-label"));
        Assert.Equal("Generated by Copilot · may be inaccurate", output.Find(".generated-label").TextContent);
        Assert.Equal("Updated 5 min ago", output.Find(".copilot-output__meta").TextContent);
        Assert.Equal("Summary", output.Find("section > p").TextContent);
    }

    [Theory]
    [InlineData(WorkItemStatus.Queued, StatusTone.Neutral)]
    [InlineData(WorkItemStatus.Running, StatusTone.Accent)]
    [InlineData(WorkItemStatus.Completed, StatusTone.Success)]
    [InlineData(WorkItemStatus.Reconnect, StatusTone.Warning)]
    [InlineData(WorkItemStatus.Failed, StatusTone.Danger)]
    [InlineData(WorkItemStatus.Cancelled, StatusTone.Neutral)]
    public void JobStatusesMapToOneChipTone(WorkItemStatus status, StatusTone tone)
    {
        // Arrange

        // Act
        var mapped = StatusTones.For(status);

        // Assert
        Assert.Equal(tone, mapped);
    }

    [Theory]
    [InlineData(StatusTone.Neutral)]
    [InlineData(StatusTone.Accent)]
    [InlineData(StatusTone.Success)]
    [InlineData(StatusTone.Warning)]
    [InlineData(StatusTone.Danger)]
    public async Task StatusChipRendersItsToneClassAndText(StatusTone tone)
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var chip = ui.Render<StatusChip>(parameters => parameters.Add(c => c.Tone, tone).AddChildContent("Running"));

        // Assert
        Assert.Equal(["status-chip", $"status-chip--{tone.ToString().ToLowerInvariant()}"], chip.Find("span").ClassList.ToArray());
        Assert.Equal("Running", chip.Find("span").TextContent);
    }
}
