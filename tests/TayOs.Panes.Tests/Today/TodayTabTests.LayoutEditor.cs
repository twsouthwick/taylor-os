using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Today;

public sealed partial class TodayTabTests
{
    [Fact]
    public async Task EditingAnUncustomizedTodayStartsFromTheDefaultAndSavingSwitchesToTheGrid()
    {
        var (context, layouts, _, focus) = EditorContext();
        await using var _ = context;
        context.Services.AddSingleton<IPageBlock>(new TestPageBlock("generic-card", Card.Create().Text("Contributed content").Build()));
        context.Services.AddSingleton<IPageBlock>(new TestPageBlock("unavailable-card", null));
        var tab = Render(context, OwnerContext());
        Assert.False(Button(tab, "Edit layout").HasAttribute("disabled"));

        await Button(tab, "Edit layout").ClickAsync(new());

        Assert.Empty(tab.FindAll(".now-next__agenda"));
        Assert.Equal([["today-now-next", "today-sources"], ["today-needs-you", "today-job-attention", "today-recommendations"], ["today-agenda"]],
            tab.FindAll(".layout-editor__column").Select(column => column.QuerySelectorAll("[data-block]")
                .Select(block => block.GetAttribute("data-block")!).ToArray()).ToArray());
        AssertFocused(focus, tab.Find("#layout-editor-heading"));
        Assert.True(Button(tab, "Reset Today to its default layout").HasAttribute("disabled"));

        await Button(tab, "Remove Jobs need attention").ClickAsync(new());
        Assert.Equal("Jobs need attention removed.", Status(tab));
        Assert.Equal(["Choose a block", "Jobs need attention (unavailable)", "The Today Paper (unavailable)", "generic-card", "unavailable-card (unavailable)"],
            tab.FindAll("#layout-editor-add-1-0 option").Select(option => option.TextContent));

        await Button(tab, "Move Agenda up").ClickAsync(new());
        Assert.Equal("Agenda moved to row 1, column 1, position 3.", Status(tab));

        await Button(tab, "Add a column to row 1").ClickAsync(new());
        AssertFocused(focus, tab.Find("#layout-editor-column-0-1"));
        await tab.Find("#layout-editor-add-0-1").ChangeAsync(new() { Value = "generic-card" });
        await Button(tab, "Add the chosen block to row 1, column 2").ClickAsync(new());
        Assert.Equal("generic-card added to row 1, column 2.", Status(tab));
        AssertFocused(focus, tab.Find("[data-block='generic-card'] strong"));
        Assert.DoesNotContain("generic-card", tab.Find("#layout-editor-add-1-0").TextContent);
        Assert.Empty(layouts.Writes);

        await Button(tab, "Save layout").ClickAsync(new());

        var (page, saved) = Assert.Single(layouts.Writes);
        Assert.Equal("today", page);
        Assert.Equal(new PageLayout([
            new PageRow([new PageColumn(["today-now-next", "today-sources", "today-agenda"]), new PageColumn(["generic-card"])]),
            new PageRow([new PageColumn(["today-needs-you", "today-recommendations"]), new PageColumn([])]),
        ]), saved);
        tab.WaitForAssertion(() =>
        {
            Assert.Empty(tab.FindAll(".layout-editor"));
            Assert.Equal(2, tab.FindAll(".page-layout__row").Count);
            Assert.Contains("Contributed content", tab.Find(".page-layout").TextContent);
        });
        Assert.Equal("Layout saved.", tab.Find(".layout-commands__status").TextContent);
        AssertFocused(context, Button(tab, "Edit layout"));
    }

    [Fact]
    public async Task CancelDiscardsTheDraftAndAFailedSaveKeepsIt()
    {
        var (context, layouts, _, focus) = EditorContext();
        await using var _ = context;
        var tab = Render(context, OwnerContext());

        await Button(tab, "Edit layout").ClickAsync(new());
        await Button(tab, "Remove row 1").ClickAsync(new());
        Assert.Empty(tab.FindAll("[data-block='today-now-next']"));
        await Button(tab, "Cancel").ClickAsync(new());

        Assert.Empty(layouts.Writes);
        Assert.Empty(tab.FindAll(".layout-editor"));
        Assert.Single(tab.FindAll(".pane-controls__top .now-next__agenda"));
        Assert.Equal("Layout changes discarded.", tab.Find(".layout-commands__status").TextContent);
        AssertFocused(context, Button(tab, "Edit layout"));

        await Button(tab, "Edit layout").ClickAsync(new());
        Assert.Single(tab.FindAll("[data-block='today-now-next']"));
        await Button(tab, "Remove Now / Next").ClickAsync(new());
        layouts.WriteFailure = new TimeoutException();
        await Button(tab, "Save layout").ClickAsync(new());

        Assert.Empty(layouts.Writes);
        Assert.Contains("couldn't be saved", tab.Find(".layout-editor__error").TextContent);
        Assert.Empty(tab.FindAll("[data-block='today-now-next']"));
    }

    [Fact]
    public async Task ResetAsksFirstThenRemovesTheSavedLayoutAndRestoresTheDefaultPresentation()
    {
        var (context, layouts, changes, focus) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you"])])]);
        var tab = Render(context, OwnerContext());
        Assert.Single(tab.FindAll(".page-layout #today-needs-you-heading"));

        await Button(tab, "Edit layout").ClickAsync(new());
        Assert.Equal([["today-needs-you"]], tab.FindAll(".layout-editor__column").Select(column =>
            column.QuerySelectorAll("[data-block]").Select(block => block.GetAttribute("data-block")!).ToArray()).ToArray());
        await Button(tab, "Reset Today to its default layout").ClickAsync(new());
        Assert.Contains("Remove your saved Today layout", tab.Find(".action-confirmation__body").TextContent);
        Assert.Empty(layouts.Writes);

        await Button(tab, "Reset layout").ClickAsync(new());
        await tab.InvokeAsync(() => changes.Publish(OwnerId, IUserPageLayouts.Changed("today")));

        Assert.Equal([("today", (PageLayout?)null)], layouts.Writes);
        tab.WaitForAssertion(() =>
        {
            Assert.Empty(tab.FindAll(".layout-editor, .page-layout"));
            Assert.Single(tab.FindAll(".pane-controls__top .now-next__agenda"));
        });
        Assert.Equal("Layout reset to the default.", tab.Find(".layout-commands__status").TextContent);
    }

    [Fact]
    public async Task UnavailableBlocksAreRemovablePlaceholdersWhileEditingAndHiddenOtherwise()
    {
        var (context, layouts, changes, focus) = EditorContext();
        await using var _ = context;
        var unavailable = new TestPageBlock("unavailable-card", null);
        context.Services.AddSingleton<IPageBlock>(unavailable);
        layouts.Today = new([new PageRow([new PageColumn(["unavailable-card", "missing-card", "today-needs-you"])])]);
        var tab = Render(context, OwnerContext());
        Assert.DoesNotContain("Unavailable", tab.Markup);

        await Button(tab, "Edit layout").ClickAsync(new());

        foreach (var id in new[] { "unavailable-card", "missing-card" })
        {
            var placeholder = tab.Find($"[data-block='{id}']");
            Assert.Equal("true", placeholder.GetAttribute("data-unavailable"));
            Assert.Contains("Unavailable", placeholder.QuerySelector(".layout-editor__badge")!.TextContent);
            Assert.Equal(["Remove"], placeholder.QuerySelectorAll("button").Select(button => button.TextContent));
        }
        Assert.Equal(["Up", "Down", "Left", "Right", "Remove"],
            tab.Find("[data-block='today-needs-you']").QuerySelectorAll("button").Select(button => button.TextContent));

        unavailable.Card = Card.Create().Text("Restored content").Build();
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.News));
        tab.WaitForAssertion(() => Assert.Null(tab.Find("[data-block='unavailable-card']").GetAttribute("data-unavailable")));

        await Button(tab, "Remove missing-card").ClickAsync(new());
        AssertFocused(focus, tab.Find("[data-block='today-needs-you'] strong"));
        await Button(tab, "Cancel").ClickAsync(new());
        tab.WaitForAssertion(() => Assert.Contains("Restored content", tab.Find(".page-layout").TextContent));
        Assert.DoesNotContain("Unavailable", tab.Markup);
    }

    [Fact]
    public async Task MoveButtonsKeepFocusOnTheMovedItemAndRespectTheLayoutLimits()
    {
        var (context, layouts, _, focus) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you", "today-agenda", "today-now-next"])])]);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        Assert.True(Button(tab, "Move Needs you up").HasAttribute("disabled"));

        await Button(tab, "Move Now / Next up").ClickAsync(new());
        AssertFocused(focus, Button(tab, "Move Now / Next up"));
        await Button(tab, "Move Now / Next up").ClickAsync(new());
        Assert.Equal("Now / Next moved to row 1, column 1, position 1.", Status(tab));
        AssertFocused(focus, tab.Find("[data-block='today-now-next'] strong"));

        await Button(tab, "Add row").ClickAsync(new());
        AssertFocused(focus, tab.Find("#layout-editor-row-1"));
        await Button(tab, "Move Agenda down").ClickAsync(new());
        Assert.Equal("Agenda moved to row 2, column 1, position 1.", Status(tab));
        await Button(tab, "Move row 2 up").ClickAsync(new());
        Assert.Equal("Row moved up. It's now row 1.", Status(tab));
        AssertFocused(focus, Button(tab, "Move row 1 down"));

        await Button(tab, "Add a column to row 1").ClickAsync(new());
        await Button(tab, "Add a column to row 1").ClickAsync(new());
        Assert.True(Button(tab, "Add a column to row 1").HasAttribute("disabled"));
        await Button(tab, "Move Agenda right").ClickAsync(new());
        await Button(tab, "Move row 1, column 2 right").ClickAsync(new());
        AssertFocused(focus, Button(tab, "Move row 1, column 3 left"));
        await Button(tab, "Remove row 1, column 1").ClickAsync(new());
        AssertFocused(focus, tab.Find("#layout-editor-column-0-0"));

        await Button(tab, "Remove row 2").ClickAsync(new());
        Assert.Equal("Row 2 removed with its 2 blocks.", Status(tab));
        AssertFocused(focus, tab.Find("#layout-editor-row-0"));
        await Button(tab, "Remove row 1").ClickAsync(new());
        AssertFocused(focus, Button(tab, "Add row"));
        Assert.Contains("This layout has no rows.", tab.Find(".layout-editor").TextContent);

        await Button(tab, "Save layout").ClickAsync(new());
        Assert.Equal(PageLayout.Empty, Assert.Single(layouts.Writes).Layout);
    }

    [Fact]
    public async Task EditingWaitsForTheSavedLayoutAndKeepsRecoveryVisible()
    {
        var failed = new FakeInbox(new PaneInboxToday([Gmail with { SyncFailed = true }], new(PaneInboxGroup.NeedsYou, 0, [])));
        var (context, layouts, _, _) = EditorContext(failed);
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you"])])]);
        layouts.PendingRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        layouts.ReadFailure = new TimeoutException();
        var tab = Render(context, OwnerContext());
        Assert.True(Button(tab, "Edit layout").HasAttribute("disabled"));
        layouts.PendingRead.SetResult();
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll("[data-state=page-layout-unavailable]")));
        Assert.True(Button(tab, "Edit layout").HasAttribute("disabled"));
        layouts.PendingRead = null;

        layouts.ReadFailure = null;
        await Button(tab, "Try again").ClickAsync(new());
        await Button(tab, "Edit layout").ClickAsync(new());

        Assert.Equal(["today-needs-you"], tab.FindAll("[data-block]").Select(block => block.GetAttribute("data-block")));
        Assert.Contains("An Inbox couldn't be refreshed.", tab.Markup);
    }

    [Fact]
    public async Task RemovingTheLastBlockFromAColumnFallsBackToTheColumnWhenNothingCanBeAdded()
    {
        var (context, layouts, _, focus) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["missing-card"]), new PageColumn(TodayBlocks)])]);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());

        await Button(tab, "Remove missing-card").ClickAsync(new());

        Assert.True(tab.Find("#layout-editor-add-0-0").HasAttribute("disabled"));
        var request = focus.Invocations["focusKey"][^1];
        Assert.Equal(["add:0:0", "column:0:0"], [request.Arguments[1], request.Arguments[2]]);
        Assert.Single(tab.FindAll("[data-focus-key='column:0:0']"));
    }

    private static readonly string[] TodayBlocks =
        ["today-now-next", "today-needs-you", "today-agenda", "today-recommendations", "today-job-attention", "today-sources", "today-paper-edition"];

    private static (BunitContext Context, FakeLayouts Layouts, FakeOwnerChanges Changes, BunitJSModuleInterop Focus) EditorContext(FakeInbox? inbox = null)
    {
        var changes = new FakeOwnerChanges(OwnerId);
        var layouts = new FakeLayouts();
        var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), inbox ?? WithMailbox());
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.Services.AddSingleton<IUserPageLayouts>(layouts);
        var focus = context.JSInterop.SetupModule("./_content/TayOs.Panes/page-layout-editor.js");
        focus.SetupVoid("focusKey", _ => true).SetVoidResult();
        return (context, layouts, changes, focus);
    }

    private static string Status(IRenderedComponent<TodayTab> tab) => tab.Find(".layout-editor__status").TextContent;

    // The editor focuses by key so it survives re-rendered rows and moved blocks.
    private static void AssertFocused(BunitJSModuleInterop focus, AngleSharp.Dom.IElement element) =>
        Assert.Equal(element.GetAttribute("data-focus-key"), focus.Invocations["focusKey"][^1].Arguments[1]);

    private static void AssertFocused(BunitContext context, AngleSharp.Dom.IElement element) =>
        context.JSInterop.Invocations["Blazor._internal.domWrapper.focus"][^1].Arguments[0].ShouldBeElementReferenceTo(element);
}
