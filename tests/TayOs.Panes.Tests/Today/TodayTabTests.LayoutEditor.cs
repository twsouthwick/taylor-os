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
    public async Task EditingAnUncustomizedTodayStartsFromTheDefault()
    {
        // Arrange
        var (context, _, _, focus) = EditorContext();
        await using var _ = context;
        var tab = Render(context, OwnerContext());

        // Act
        await Button(tab, "Edit layout").ClickAsync(new());

        // Assert
        Assert.Empty(tab.FindAll(".page-layout"));
        Assert.Equal([["today-now-next", "today-sources"], ["today-needs-you", "today-job-attention", "today-recommendations"], ["today-agenda"]],
            tab.FindAll(".layout-editor__column").Select(column => column.QuerySelectorAll("[data-block]")
                .Select(block => block.GetAttribute("data-block")!).ToArray()).ToArray());
        AssertFocused(focus, tab.Find("#layout-editor-heading"));
        Assert.True(Button(tab, "Reset Today to its default layout").HasAttribute("disabled"));
    }

    [Fact]
    public async Task UncustomizedTodayOffersEditingOnceTheDefaultLayoutIsVisible()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;

        // Act
        var tab = Render(context, OwnerContext());

        // Assert
        Assert.False(Button(tab, "Edit layout").HasAttribute("disabled"));
    }

    [Fact]
    public async Task RemovingABlockMakesItAvailableToChooseAgain()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        AddEditorCards(context);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());

        // Act
        await Button(tab, "Remove Jobs need attention").ClickAsync(new());

        // Assert
        Assert.Equal("Jobs need attention removed.", Status(tab));
        Assert.Equal(["Choose a block", "Jobs need attention (unavailable)", "The Today Paper (unavailable)", "generic-card", "unavailable-card (unavailable)"],
            tab.FindAll("#layout-editor-add-1-0 option").Select(option => option.TextContent));
    }

    [Fact]
    public async Task AddingTheChosenBlockFocusesItAndRemovesItFromTheChoicesWithoutSaving()
    {
        // Arrange
        var (context, layouts, _, focus) = EditorContext();
        await using var _ = context;
        AddEditorCards(context);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        await Button(tab, "Add a column to row 1").ClickAsync(new());
        await tab.Find("#layout-editor-add-0-1").ChangeAsync(new() { Value = "generic-card" });

        // Act
        await Button(tab, "Add the chosen block to row 1, column 2").ClickAsync(new());

        // Assert
        Assert.Equal("generic-card added to row 1, column 2.", Status(tab));
        AssertFocused(focus, tab.Find("[data-block='generic-card'] strong"));
        Assert.DoesNotContain("generic-card", tab.Find("#layout-editor-add-1-0").TextContent);
        Assert.Empty(layouts.Writes);
    }

    [Fact]
    public async Task MovingAgendaUpFromTheSecondRowAnnouncesItsNewPosition()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());

        // Act
        await Button(tab, "Move Agenda up").ClickAsync(new());

        // Assert
        Assert.Equal("Agenda moved to row 1, column 1, position 3.", Status(tab));
    }

    [Fact]
    public async Task SavingTodayEditsRendersTheNewLayout()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddEditorCards(context);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        await Button(tab, "Remove Jobs need attention").ClickAsync(new());
        await Button(tab, "Move Agenda up").ClickAsync(new());
        await Button(tab, "Add a column to row 1").ClickAsync(new());
        await tab.Find("#layout-editor-add-0-1").ChangeAsync(new() { Value = "generic-card" });
        await Button(tab, "Add the chosen block to row 1, column 2").ClickAsync(new());

        // Act
        await Button(tab, "Save layout").ClickAsync(new());

        // Assert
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
    public async Task CancelDiscardsTheDraftWithoutSaving()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        var tab = Render(context, OwnerContext());

        await Button(tab, "Edit layout").ClickAsync(new());
        await Button(tab, "Remove row 1").ClickAsync(new());

        // Act
        await Button(tab, "Cancel").ClickAsync(new());

        // Assert
        Assert.Empty(layouts.Writes);
        Assert.Empty(tab.FindAll(".layout-editor"));
        Assert.Single(tab.FindAll(".page-layout #today-agenda-heading"));
        Assert.Equal("Layout changes discarded.", tab.Find(".layout-commands__status").TextContent);
        AssertFocused(context, Button(tab, "Edit layout"));
    }

    [Fact]
    public async Task RemovingARowRemovesItsBlocksFromTheDraft()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());

        // Act
        await Button(tab, "Remove row 1").ClickAsync(new());

        // Assert
        Assert.Empty(tab.FindAll("[data-block='today-now-next']"));
    }

    [Fact]
    public async Task ReopeningTheEditorAfterCancellingStartsFromTheSavedLayout()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        await Button(tab, "Remove row 1").ClickAsync(new());
        await Button(tab, "Cancel").ClickAsync(new());

        // Act
        await Button(tab, "Edit layout").ClickAsync(new());

        // Assert
        Assert.Single(tab.FindAll("[data-block='today-now-next']"));
    }

    [Fact]
    public async Task AFailedSaveKeepsTheDraft()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        await Button(tab, "Remove Now / Next").ClickAsync(new());
        layouts.WriteFailure = new TimeoutException();

        // Act
        await Button(tab, "Save layout").ClickAsync(new());

        // Assert
        Assert.Empty(layouts.Writes);
        Assert.Contains("couldn't be saved", tab.Find(".layout-editor__error").TextContent);
        Assert.Empty(tab.FindAll("[data-block='today-now-next']"));
    }

    [Fact]
    public async Task ResetAsksForConfirmationBeforeRemovingTheSavedLayout()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you"])])]);
        var tab = Render(context, OwnerContext());
        var initialNeedsYouCount = tab.FindAll(".page-layout #today-needs-you-heading").Count;
        await Button(tab, "Edit layout").ClickAsync(new());

        // Act
        await Button(tab, "Reset Today to its default layout").ClickAsync(new());

        // Assert
        Assert.Equal(1, initialNeedsYouCount);
        Assert.Contains("Remove your saved Today layout", tab.Find(".action-confirmation__body").TextContent);
        Assert.Equal([["today-needs-you"]], tab.FindAll(".layout-editor__column").Select(column =>
            column.QuerySelectorAll("[data-block]").Select(block => block.GetAttribute("data-block")!).ToArray()).ToArray());
        Assert.Empty(layouts.Writes);
    }

    [Fact]
    public async Task ConfirmingResetRemovesTheSavedLayoutAndRestoresTheDefault()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you"])])]);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        await Button(tab, "Reset Today to its default layout").ClickAsync(new());

        // Act
        await Button(tab, "Reset layout").ClickAsync(new());

        // Assert
        Assert.Equal([("today", (PageLayout?)null)], layouts.Writes);
        tab.WaitForAssertion(() =>
        {
            Assert.Empty(tab.FindAll(".layout-editor"));
            Assert.Single(tab.FindAll(".page-layout #today-agenda-heading"));
        });
        Assert.Equal("Layout reset to the default.", tab.Find(".layout-commands__status").TextContent);
    }

    [Fact]
    public async Task UnavailableBlocksAreRemovablePlaceholdersWhileEditing()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        var unavailable = new TestPageBlock("unavailable-card", null);
        context.Services.AddSingleton<IPageBlock>(unavailable);
        layouts.Today = new([new PageRow([new PageColumn(["unavailable-card", "missing-card", "today-needs-you"])])]);
        var tab = Render(context, OwnerContext());
        // Act
        await Button(tab, "Edit layout").ClickAsync(new());

        // Assert
        Assert.Equal(["unavailable-card", "missing-card", "today-needs-you"],
            tab.FindAll(".layout-editor__column [data-block]").Select(block => block.GetAttribute("data-block")));
        foreach (var id in new[] { "unavailable-card", "missing-card" })
        {
            var placeholder = tab.Find($"[data-block='{id}']");
            Assert.Equal("true", placeholder.GetAttribute("data-unavailable"));
            Assert.Contains("Unavailable", placeholder.QuerySelector(".layout-editor__badge")!.TextContent);
            Assert.Equal(["Remove"], placeholder.QuerySelectorAll("button").Select(button => button.TextContent));
        }
        Assert.Equal(["Up", "Down", "Left", "Right", "Remove"],
            tab.Find("[data-block='today-needs-you']").QuerySelectorAll("button").Select(button => button.TextContent));
    }

    [Fact]
    public async Task ATopicRefreshRestoresAnUnavailableBlockWhileEditing()
    {
        // Arrange
        var (context, layouts, changes, _) = EditorContext();
        await using var _ = context;
        var unavailable = new TestPageBlock("unavailable-card", null);
        context.Services.AddSingleton<IPageBlock>(unavailable);
        layouts.Today = new([new PageRow([new PageColumn(["unavailable-card", "missing-card", "today-needs-you"])])]);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        unavailable.Card = Card.Create().Text("Restored content").Build();

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.News));

        // Assert
        tab.WaitForAssertion(() => Assert.Null(tab.Find("[data-block='unavailable-card']").GetAttribute("data-unavailable")));
    }

    [Fact]
    public async Task OnlyAvailableBlocksRenderOutsideTheEditor()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        context.Services.AddSingleton<IPageBlock>(new TestPageBlock("unavailable-card", Card.Create().Text("Restored content").Build()));
        context.Services.AddSingleton<IPageBlock>(new TestPageBlock("empty-card", null));
        layouts.Today = new([new PageRow([new PageColumn(["unavailable-card", "missing-card", "empty-card", "today-needs-you"])])]);

        // Act
        var tab = Render(context, OwnerContext());

        // Assert
        Assert.Contains("Restored content", tab.Find(".page-layout").TextContent);
        Assert.DoesNotContain("Unavailable", tab.Markup);
    }

    [Fact]
    public async Task RemovingAMissingBlockFocusesTheNextAvailableBlock()
    {
        // Arrange
        var (context, layouts, _, focus) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["missing-card", "today-needs-you"])])]);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());

        // Act
        await Button(tab, "Remove missing-card").ClickAsync(new());

        // Assert
        AssertFocused(focus, tab.Find("[data-block='today-needs-you'] strong"));
    }

    [Fact]
    public async Task CancellingEditingShowsTheBlocksThatBecameAvailableWhileEditing()
    {
        // Arrange
        var (context, layouts, changes, _) = EditorContext();
        await using var _ = context;
        var unavailable = new TestPageBlock("unavailable-card", null);
        context.Services.AddSingleton<IPageBlock>(unavailable);
        layouts.Today = new([new PageRow([new PageColumn(["unavailable-card", "missing-card", "today-needs-you"])])]);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        unavailable.Card = Card.Create().Text("Restored content").Build();
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.News));
        tab.WaitForElement("[data-block='unavailable-card']:not([data-unavailable])");
        await Button(tab, "Remove missing-card").ClickAsync(new());

        // Act
        await Button(tab, "Cancel").ClickAsync(new());

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("Restored content", tab.Find(".page-layout").TextContent));
        Assert.DoesNotContain("Unavailable", tab.Markup);
    }

    [Theory]
    [InlineData(0, "Move Now / Next up", null, null, "Move Now / Next up")]
    [InlineData(1, "Move Now / Next up", "Now / Next moved to row 1, column 1, position 1.", "[data-block='today-now-next'] strong", null)]
    [InlineData(2, "Add row", null, "#layout-editor-row-1", null)]
    [InlineData(3, "Move Agenda down", "Agenda moved to row 2, column 1, position 1.", null, null)]
    [InlineData(4, "Move row 2 up", "Row moved up. It's now row 1.", null, "Move row 1 down")]
    [InlineData(5, "Add a column to row 1", null, "#layout-editor-column-0-1", null)]
    [InlineData(6, "Add a column to row 1", null, null, null)]
    [InlineData(8, "Move row 1, column 2 right", null, null, "Move row 1, column 3 left")]
    [InlineData(9, "Remove row 1, column 1", null, "#layout-editor-column-0-0", null)]
    [InlineData(10, "Remove row 2", "Row 2 removed with its 2 blocks.", "#layout-editor-row-0", null)]
    [InlineData(11, "Remove row 1", null, null, "Add row")]
    public async Task EditingTheLayoutReportsTheChangeAndKeepsFocusInTheEditor(
        int previousSteps, string command, string? status, string? focusSelector, string? focusButton)
    {
        // Arrange
        var (context, layouts, _, focus) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you", "today-agenda", "today-now-next"])])]);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        string[] commands = ["Move Now / Next up", "Move Now / Next up", "Add row", "Move Agenda down",
            "Move row 2 up", "Add a column to row 1", "Add a column to row 1", "Move Agenda right",
            "Move row 1, column 2 right", "Remove row 1, column 1", "Remove row 2"];
        foreach (var prerequisite in commands.Take(previousSteps))
            await Button(tab, prerequisite).ClickAsync(new());

        // Act
        await Button(tab, command).ClickAsync(new());

        // Assert
        if (status is not null)
            Assert.Equal(status, Status(tab));
        if (focusSelector is not null)
            AssertFocused(focus, tab.Find(focusSelector));
        if (focusButton is not null)
            AssertFocused(focus, Button(tab, focusButton));
        if (previousSteps == 6)
            Assert.True(Button(tab, command).HasAttribute("disabled"));
        if (command == "Remove row 1")
            Assert.Contains("This layout has no rows.", tab.Find(".layout-editor").TextContent);
    }

    [Fact]
    public async Task TheFirstBlockCannotMoveUpInTheFirstColumn()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you", "today-agenda", "today-now-next"])])]);
        var tab = Render(context, OwnerContext());

        // Act
        await Button(tab, "Edit layout").ClickAsync(new());

        // Assert
        Assert.True(Button(tab, "Move Needs you up").HasAttribute("disabled"));
    }

    [Fact]
    public async Task SavingAfterRemovingTheLastRowPersistsAnEmptyLayout()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you", "today-agenda", "today-now-next"])])]);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());
        await Button(tab, "Remove row 1").ClickAsync(new());

        // Act
        await Button(tab, "Save layout").ClickAsync(new());

        // Assert
        Assert.Equal(PageLayout.Empty, Assert.Single(layouts.Writes).Layout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditLayoutIsDisabledWhileTheSavedLayoutIsPendingOrUnavailable(bool fail)
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you"])])]);
        if (fail)
            layouts.ReadFailure = new TimeoutException();
        else
            layouts.PendingRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Act
        var tab = Render(context, OwnerContext());

        // Assert
        if (fail)
            tab.WaitForAssertion(() => Assert.Single(tab.FindAll("[data-state=page-layout-unavailable]")));
        Assert.True(Button(tab, "Edit layout").HasAttribute("disabled"));
    }

    [Fact]
    public async Task EditingAfterRetryUsesTheSavedLayoutAndKeepsRecoveryVisible()
    {
        // Arrange
        var failed = new FakeInbox(new PaneInboxToday([Gmail with { SyncFailed = true }], new(PaneInboxGroup.NeedsYou, 0, [])));
        var (context, layouts, _, _) = EditorContext(failed);
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["today-needs-you"])])]);
        layouts.ReadFailure = new TimeoutException();
        var tab = Render(context, OwnerContext());
        tab.WaitForElement("[data-state=page-layout-unavailable]");

        layouts.ReadFailure = null;
        await Button(tab, "Try again").ClickAsync(new());

        // Act
        await Button(tab, "Edit layout").ClickAsync(new());

        // Assert
        Assert.Equal(["today-needs-you"], tab.FindAll("[data-block]").Select(block => block.GetAttribute("data-block")));
        Assert.Contains("An Inbox couldn't be refreshed.", tab.Markup);
    }

    [Fact]
    public async Task RemovingTheLastBlockFromAColumnFallsBackToTheColumnWhenNothingCanBeAdded()
    {
        // Arrange
        var (context, layouts, _, focus) = EditorContext();
        await using var _ = context;
        layouts.Today = new([new PageRow([new PageColumn(["missing-card"]), new PageColumn(TodayBlocks)])]);
        var tab = Render(context, OwnerContext());
        await Button(tab, "Edit layout").ClickAsync(new());

        // Act
        await Button(tab, "Remove missing-card").ClickAsync(new());

        // Assert
        Assert.True(tab.Find("#layout-editor-add-0-0").HasAttribute("disabled"));
        var request = focus.Invocations["focusKey"][^1];
        Assert.Equal(["add:0:0", "column:0:0"], [request.Arguments[1], request.Arguments[2]]);
        Assert.Single(tab.FindAll("[data-focus-key='column:0:0']"));
    }

    private static void AddEditorCards(BunitContext context)
    {
        context.Services.AddSingleton<IPageBlock>(new TestPageBlock("generic-card", Card.Create().Text("Contributed content").Build()));
        context.Services.AddSingleton<IPageBlock>(new TestPageBlock("unavailable-card", null));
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
