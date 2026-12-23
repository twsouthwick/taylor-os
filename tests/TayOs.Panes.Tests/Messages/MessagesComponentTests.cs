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
    public async Task RailHidesOlderUntilThereAreOlderThreadsAndReportsTheChosenView()
    {
        await using var ui = new BunitContext();
        MessagesView? chosen = null;

        var model = new MessagesRailData(MessagesView.NeedsYou, EventCallback.Factory.Create<MessagesView>(this, view => chosen = view),
            3, 1, 0, null, null, [Work], Now);
        var rail = ui.Render<MessagesRail>(parameters => parameters.Add(r => r.Model, model));

        Assert.Equal(["Recent", "Needs you", "Action items", "Digest"], rail.FindAll(".pane-rail-item__text").Select(text => text.TextContent));
        Assert.Equal(["3", "1"], rail.FindAll(".pane-rail-item__count").Select(count => count.TextContent));
        Assert.Equal("Needs you", rail.Find("[aria-current=page] .pane-rail-item__text").TextContent);

        rail.Render(parameters => parameters.Add(r => r.Model, model with { OlderCount = 2, OpenActionCount = 4, TopicCount = 5 }));
        Assert.Equal(["Recent", "Needs you", "Older in digest", "Action items", "Digest"],
            rail.FindAll(".pane-rail-item__text").Select(text => text.TextContent));
        await rail.InvokeAsync(() => rail.FindAll(".pane-rail-item")[3].Click());
        Assert.Equal(MessagesView.ActionItems, chosen);
    }

    [Fact]
    public async Task ThreadRowIsOneSelectableButtonWithFacts()
    {
        await using var ui = new BunitContext();
        var selected = 0;

        var row = ui.Render<ThreadRow>(parameters => parameters
            .Add(r => r.Thread, Budget with { Subject = " " }).Add(r => r.Connection, Work).Add(r => r.Now, Now)
            .Add(r => r.Selected, true).Add(r => r.OnSelected, () => selected++));

        Assert.Equal("true", row.Find("button.thread-row").GetAttribute("aria-current"));
        Assert.Equal("(No subject)", row.Find(".thread-row__subject").TextContent);
        Assert.Equal("Needs you", row.Find(".status-chip").TextContent);
        Assert.Equal("Outlook · Work mail", row.Find(".thread-source").TextContent);
        Assert.Single(row.FindAll("button"));
        await row.InvokeAsync(() => row.Find("button").Click());
        Assert.Equal(1, selected);
    }

    [Fact]
    public async Task ThreadListDispatchesSelectionFromVirtualizedRows()
    {
        await using var ui = new BunitContext();
        PaneMessageThread? selected = null;

        var list = ui.Render<ThreadList>(parameters => parameters
            .Add(l => l.Model, new ThreadListData([Budget], [Work], Now, Budget.Key,
                EventCallback.Factory.Create<PaneMessageThread>(this, thread => selected = thread), "Conversations", "older-threads")));
        Assert.NotNull(list.Find(".thread-list.older-threads[role=list] [role=listitem] .thread-row[aria-current=true]"));
        await list.InvokeAsync(() => list.Find(".thread-row").Click());
        Assert.Same(Budget, selected);
    }

    [Fact]
    public async Task ActionItemRowOffersTheActionsForItsState()
    {
        await using var ui = new BunitContext();
        var states = new List<PaneActionItemState>();
        var opened = 0;

        var row = ui.Render<ActionItemRow>(parameters => parameters
            .Add(r => r.Item, Approve).Add(r => r.CanOpen, true).Add(r => r.OnOpen, () => opened++)
            .Add(r => r.OnStateChanged, state => states.Add(state)));

        Assert.Equal(["Budget review", "Done", "Dismiss"], row.FindAll("button").Select(button => button.TextContent));
        await row.InvokeAsync(() => row.Find("button.action-thread").Click());
        await row.InvokeAsync(() => row.Find("button.action-dismiss").Click());
        Assert.Equal(1, opened);
        Assert.Equal([PaneActionItemState.Dismissed], states);

        row.Render(parameters => parameters.Add(r => r.Item, Approve with { State = PaneActionItemState.Dismissed })
            .Add(r => r.ShowThread, false).Add(r => r.Saving, true));
        Assert.Equal("dismissed", row.Find(".action-item").GetAttribute("data-state"));
        Assert.Empty(row.FindAll(".action-facts, .action-thread"));
        Assert.True(Assert.Single(row.FindAll("button")).HasAttribute("disabled"));
    }

    [Fact]
    public async Task ActionItemListSeparatesDismissedItems()
    {
        await using var ui = new BunitContext();

        var list = ui.Render<ActionItemList>(parameters => parameters
            .Add(l => l.Model, new ActionItemListData(
                [Approve, Approve with { Key = "b", Action = "Ignore", State = PaneActionItemState.Dismissed }],
                _ => false, _ => false, default, default)));

        Assert.Equal(["Approve"], list.FindAll(".action-items > .action-item-list .action-text").Select(text => text.TextContent));
        Assert.Equal("1 dismissed item", list.Find(".dismissed-actions summary").TextContent);
        Assert.Equal("span", list.Find(".action-thread").LocalName);
    }

    [Fact]
    public async Task DigestStatusReportsTheRefreshAndWhetherTheLastDigestIsKept()
    {
        await using var ui = new BunitContext();
        var job = new WorkItemProgress("d", "messages", "Refresh", WorkItemStatus.Failed, 0, "Timed out.", Now, [], [], MailJobKinds.DigestMessages);

        var model = new DigestStatusData(job, "Check Queue.", false);
        var status = ui.Render<DigestStatus>(parameters => parameters.Add(s => s.Model, model));

        Assert.Equal("The digest wasn't refreshed. Timed out.", status.Find("[data-state=digest-failed]").TextContent);
        Assert.Equal("Check Queue.", status.Find("[data-state=digest-notice]").TextContent);
        status.Render(parameters => parameters.Add(s => s.Model, model with { HasDigest = true }));
        Assert.EndsWith("Your last digest is still shown.", status.Find("[data-state=digest-failed]").TextContent);
    }

    [Fact]
    public async Task ThreadDetailShowsTheDigestSummaryAndItsActionItemsAsGenerated()
    {
        await using var ui = new BunitContext();

        var model = new ThreadDetailData(Budget, Work, Now, new(Budget.Key, Budget.Subject, "Dana needs approval.", true, Now),
            [Approve], _ => false, default);
        var detail = ui.Render<ThreadDetail>(parameters => parameters.Add(d => d.Model, model));

        Assert.Equal("Budget review", detail.Find("h3").TextContent);
        Assert.Equal("Needs you", detail.Find(".pane-detail__meta .status-chip").TextContent);
        var output = detail.Find(".copilot-output");
        Assert.Equal("Dana needs approval.", output.QuerySelector(".digest-summary")?.TextContent);
        Assert.Equal("Approve", output.QuerySelector(".action-text")?.TextContent);
        Assert.Null(output.QuerySelector(".action-thread"));

        detail.Render(parameters => parameters.Add(d => d.Model, model with { Thread = null }));
        Assert.Contains("Select a conversation", detail.Find("[data-state=no-selection]").TextContent);
    }
}
