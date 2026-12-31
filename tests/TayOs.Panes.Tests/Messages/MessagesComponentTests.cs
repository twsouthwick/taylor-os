using Bunit;
using Microsoft.AspNetCore.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Messages;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Messages;

[Trait("Category", "Unit")]
public sealed class MessagesComponentTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly PaneMessageConnection Work = new("work", "Work mail", new MessageSourceKind("Outlook"), MessageConnectionState.Connected, Now);
    private static readonly PaneMessageThread Budget = new("mail.work.budget", "work", new MessageSourceKind("Outlook"), "Budget review", 2, 3,
        Now.AddHours(-1), true);
    private static readonly PaneActionItem Approve = new("a", Budget.Key, Budget.Subject, "Approve", PaneActionAssignee.Me,
        new DateOnly(2026, 12, 18), Now);

    [Fact]
    public async Task RailHidesOlderUntilThereAreOlderThreadsAndCountsTheCurrentViews()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var rail = RenderRail(ui, RailModel(_ => { }));

        // Assert
        Assert.Equal(["Recent", "Needs you", "Action items", "Digest"], rail.RailItems().Select(item => item.RailText()));
        Assert.Equal(["3", "1", null, null], rail.RailItems().Select(item => item.RailCount()));
        Assert.Equal("Needs you", rail.SelectedRailItem().RailText());
    }

    [Fact]
    public async Task RailShowsOlderOnceThereAreOlderThreads()
    {
        // Arrange
        await using var ui = new BunitContext();
        var model = RailModel(_ => { });
        var rail = RenderRail(ui, model);

        // Act
        rail.Render(parameters => parameters.Add(r => r.Model, model with { OlderCount = 2, OpenActionCount = 4, TopicCount = 5 }));

        // Assert
        Assert.Equal(["Recent", "Needs you", "Older in digest", "Action items", "Digest"], rail.RailItems().Select(item => item.RailText()));
    }

    [Fact]
    public async Task ChoosingAViewInTheRailReportsIt()
    {
        // Arrange
        await using var ui = new BunitContext();
        MessagesView? chosen = null;
        var rail = RenderRail(ui, RailModel(view => chosen = view) with { OlderCount = 2, OpenActionCount = 4, TopicCount = 5 });

        // Act
        await rail.InvokeAsync(() => rail.RailItem("Action items").Click());

        // Assert
        Assert.Equal(MessagesView.ActionItems, chosen);
    }

    [Fact]
    public async Task ThreadRowIsOneSelectableButtonWithFacts()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var row = RenderThreadRow(ui, () => { });

        // Assert
        Assert.Equal("true", row.Find("button.thread-row").GetAttribute("aria-current"));
        Assert.Equal("(No subject)", row.Find(".thread-row__subject").TextContent);
        Assert.Equal("Needs you", row.Find(".status-chip").TextContent);
        Assert.Equal("Outlook · Work mail", row.Find(".thread-source").TextContent);
        Assert.Single(row.FindAll("button"));
    }

    [Fact]
    public async Task ClickingAThreadRowSelectsIt()
    {
        // Arrange
        await using var ui = new BunitContext();
        var selected = 0;
        var row = RenderThreadRow(ui, () => selected++);

        // Act
        await row.InvokeAsync(() => row.Find("button").Click());

        // Assert
        Assert.Equal(1, selected);
    }

    [Fact]
    public async Task ThreadListMarksTheSelectedRowInAVirtualizedList()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var list = RenderThreadList(ui, _ => { });

        // Assert
        Assert.NotNull(list.Find(".thread-list.older-threads[role=list] [role=listitem] .thread-row[aria-current=true]"));
    }

    [Fact]
    public async Task ThreadListDispatchesSelectionFromVirtualizedRows()
    {
        // Arrange
        await using var ui = new BunitContext();
        PaneMessageThread? selected = null;
        var list = RenderThreadList(ui, thread => selected = thread);

        // Act
        await list.InvokeAsync(() => list.Find(".thread-row").Click());

        // Assert
        Assert.Same(Budget, selected);
    }

    [Fact]
    public async Task ActionItemRowOffersTheActionsForItsState()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var row = RenderActionItemRow(ui, () => { }, _ => { });

        // Assert
        Assert.Equal(["Budget review", "Done", "Dismiss"], row.FindAll("button").Select(button => button.TextContent));
    }

    [Fact]
    public async Task ClickingAnActionItemsThreadOpensIt()
    {
        // Arrange
        await using var ui = new BunitContext();
        var states = new List<PaneActionItemState>();
        var opened = 0;
        var row = RenderActionItemRow(ui, () => opened++, state => states.Add(state));

        // Act
        await row.InvokeAsync(() => row.Find("button.action-thread").Click());

        // Assert
        Assert.Equal(1, opened);
        Assert.Empty(states);
    }

    [Fact]
    public async Task DismissingAnActionItemReportsTheDismissedState()
    {
        // Arrange
        await using var ui = new BunitContext();
        var states = new List<PaneActionItemState>();
        var opened = 0;
        var row = RenderActionItemRow(ui, () => opened++, state => states.Add(state));

        // Act
        await row.InvokeAsync(() => row.Find("button.action-dismiss").Click());

        // Assert
        Assert.Equal([PaneActionItemState.Dismissed], states);
        Assert.Equal(0, opened);
    }

    [Fact]
    public async Task ASavingDismissedActionItemHidesItsFactsAndDisablesItsAction()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var row = ui.Render<ActionItemRow>(parameters => parameters
            .Add(r => r.Item, Approve with { State = PaneActionItemState.Dismissed }).Add(r => r.CanOpen, true)
            .Add(r => r.ShowThread, false).Add(r => r.Saving, true));

        // Assert
        Assert.Equal("dismissed", row.Find(".action-item").GetAttribute("data-state"));
        Assert.Empty(row.FindAll(".action-facts, .action-thread"));
        Assert.True(Assert.Single(row.FindAll("button")).HasAttribute("disabled"));
    }

    [Fact]
    public async Task ActionItemListSeparatesDismissedItems()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var list = ui.Render<ActionItemList>(parameters => parameters
            .Add(l => l.Model, new ActionItemListData(
                [Approve, Approve with { Key = "b", Action = "Ignore", State = PaneActionItemState.Dismissed }],
                _ => false, _ => false, default, default)));

        // Assert
        Assert.Equal(["Approve"], list.FindAll(".action-items > .action-item-list .action-text").Select(text => text.TextContent));
        Assert.Equal("1 dismissed item", list.Find(".dismissed-actions summary").TextContent);
        Assert.Equal("span", list.Find(".action-thread").LocalName);
    }

    [Fact]
    public async Task DigestStatusReportsTheRefreshAndWhetherTheLastDigestIsKept()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var status = ui.Render<DigestStatus>(parameters => parameters.Add(s => s.Model, FailedDigestStatus));

        // Assert
        Assert.Equal("The digest wasn't refreshed. Timed out.", status.Find("[data-state=digest-failed]").TextContent);
        Assert.Equal("Check Queue.", status.Find("[data-state=digest-notice]").TextContent);
    }

    [Fact]
    public async Task DigestStatusSaysTheLastDigestIsStillShownWhenThereIsOne()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var status = ui.Render<DigestStatus>(parameters => parameters.Add(s => s.Model, FailedDigestStatus with { HasDigest = true }));

        // Assert
        Assert.EndsWith("Your last digest is still shown.", status.Find("[data-state=digest-failed]").TextContent);
    }

    [Fact]
    public async Task ThreadDetailShowsTheDigestSummaryAndItsActionItemsAsGenerated()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var detail = RenderThreadDetail(ui, ThreadDetailModel);

        // Assert
        Assert.Equal("Budget review", detail.Find("h3").TextContent);
        Assert.Equal("Needs you", detail.Find("header .status-chip").TextContent);
        var output = detail.Find(".copilot-output");
        Assert.Equal("Dana needs approval.", output.QuerySelector(".digest-summary")?.TextContent);
        Assert.Equal("Approve", output.QuerySelector(".action-text")?.TextContent);
        Assert.Null(output.QuerySelector(".action-thread"));
    }

    [Fact]
    public async Task ThreadDetailAsksForAConversationWhenNoneIsSelected()
    {
        // Arrange
        await using var ui = new BunitContext();

        // Act
        var detail = RenderThreadDetail(ui, ThreadDetailModel with { Thread = null });

        // Assert
        Assert.Contains("Select a conversation", detail.Find("[data-state=no-selection]").TextContent);
    }

    private static readonly DigestStatusData FailedDigestStatus = new(
        new WorkItemProgress("d", "messages", "Refresh", WorkItemStatus.Failed, 0, "Timed out.", Now, [], [], MailJobKinds.DigestMessages),
        "Check Queue.", false);

    private static IRenderedComponent<ThreadRow> RenderThreadRow(BunitContext ui, Action selected) =>
        ui.Render<ThreadRow>(parameters => parameters
            .Add(r => r.Thread, Budget with { Subject = " " }).Add(r => r.Connection, Work).Add(r => r.Now, Now)
            .Add(r => r.Selected, true).Add(r => r.OnSelected, selected));

    private IRenderedComponent<ThreadList> RenderThreadList(BunitContext ui, Action<PaneMessageThread> selected) =>
        ui.Render<ThreadList>(parameters => parameters
            .Add(l => l.Model, new ThreadListData([Budget], [Work], Now, Budget.Key,
                EventCallback.Factory.Create(this, selected), "Conversations", "older-threads")));

    private static IRenderedComponent<ActionItemRow> RenderActionItemRow(BunitContext ui, Action opened, Action<PaneActionItemState> stateChanged) =>
        ui.Render<ActionItemRow>(parameters => parameters
            .Add(r => r.Item, Approve).Add(r => r.CanOpen, true).Add(r => r.OnOpen, opened)
            .Add(r => r.OnStateChanged, stateChanged));

    private static readonly ThreadDetailData ThreadDetailModel = new(Budget, Work, Now,
        new(Budget.Key, Budget.Subject, "Dana needs approval.", true, Now), [Approve], _ => false, default);

    private static MessagesRailData RailModel(Action<MessagesView> chosen) =>
        new(MessagesView.NeedsYou, EventCallback.Factory.Create(new object(), chosen), 3, 1, 0, null, null, [Work], Now);

    private static IRenderedComponent<MessagesRail> RenderRail(BunitContext ui, MessagesRailData model) =>
        ui.Render<MessagesRail>(parameters => parameters.Add(r => r.Model, model));

    private static IRenderedComponent<ThreadDetail> RenderThreadDetail(BunitContext ui, ThreadDetailData model) =>
        ui.Render<ThreadDetail>(parameters => parameters.Add(d => d.Model, model));

}
