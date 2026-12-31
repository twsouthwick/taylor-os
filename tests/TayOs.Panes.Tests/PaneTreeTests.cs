using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using TayOs.Components.Panes.Layout;
using Xunit;

namespace TayOs.Panes.Tests;

[Trait("Category", "Unit")]
public sealed class PaneTreeTests
{
    private static readonly PaneTreeNode Archive = new("archive", "Archive")
    {
        Checkable = true,
        Children = [new("projects", "Projects") { Checkable = true, Count = 0 }]
    };

    [Fact]
    public async Task TreeStartsWithCollapsedCheckableRoots()
    {
        // Arrange
        await using var ui = CreateContext();

        // Act
        var tree = RenderArchiveTree(ui, []);

        // Assert
        var root = tree.Find("[role=tree]");
        Assert.Equal("Folders", root.GetAttribute("aria-label"));
        Assert.Equal("true", root.GetAttribute("aria-multiselectable"));
        Assert.Equal("false", Item(tree, "Archive").GetAttribute("aria-expanded"));
        Assert.Single(tree.FindAll("[role=treeitem]"));
    }

    [Fact]
    public async Task ExpandingABranchShowsItsChildrenAtTheNextLevel()
    {
        // Arrange
        await using var ui = CreateContext();
        var tree = RenderArchiveTree(ui, []);

        // Act
        await Item(tree, "Archive").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());

        // Assert
        Assert.Equal("true", Item(tree, "Archive").GetAttribute("aria-expanded"));
        Assert.Equal("2", Item(tree, "Projects").GetAttribute("aria-level"));
        Assert.Equal("0", Item(tree, "Projects").QuerySelector(".pane-tree__count")!.TextContent);
    }

    [Fact]
    public async Task CheckingABranchDoesNotCheckItsChildren()
    {
        // Arrange
        await using var ui = CreateContext();
        var changes = new List<PaneTreeCheckChange>();
        var tree = RenderArchiveTree(ui, changes);
        await Item(tree, "Archive").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());

        // Act
        await Item(tree, "Archive").QuerySelector(".pane-tree__check")!.ClickAsync(new());

        // Assert
        Assert.Equal(new PaneTreeCheckChange("archive", true), Assert.Single(changes));
        Assert.Equal("true", Item(tree, "Archive").GetAttribute("aria-checked"));
        Assert.Equal("false", Item(tree, "Projects").GetAttribute("aria-checked"));
    }

    [Fact]
    public async Task ExpandsAndCollapsesWithoutCheckingChildren()
    {
        // Arrange
        await using var ui = CreateContext();
        var changes = new List<PaneTreeCheckChange>();
        var tree = RenderArchiveTree(ui, changes);
        await Item(tree, "Archive").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());
        await Item(tree, "Archive").QuerySelector(".pane-tree__check")!.ClickAsync(new());

        // Act
        await Item(tree, "Archive").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());

        // Assert
        Assert.Equal("false", Item(tree, "Archive").GetAttribute("aria-expanded"));
        Assert.Single(tree.FindAll("[role=treeitem]"));
        Assert.Single(changes);
    }

    [Fact]
    public async Task ACheckedDescendantStartsItsBranchExpanded()
    {
        // Arrange
        await using var ui = CreateContext();

        // Act
        var tree = RenderUnavailableTree(ui, []);

        // Assert
        Assert.Equal("true", Item(tree, "Archive").GetAttribute("aria-expanded"));
        Assert.Equal("true", Item(tree, "Projects").GetAttribute("aria-checked"));
    }

    [Fact]
    public async Task ACollapsedBranchShowsThatItContainsCheckedItems()
    {
        // Arrange
        await using var ui = CreateContext();
        var tree = RenderUnavailableTree(ui, []);

        // Act
        await Key(tree, "Archive", "ArrowLeft");

        // Assert
        var archive = Item(tree, "Archive");
        Assert.Equal("false", archive.GetAttribute("aria-expanded"));
        Assert.Equal("false", archive.GetAttribute("aria-checked"));
        Assert.Contains("Contains checked items.", archive.GetAttribute("aria-description"));
        Assert.NotNull(archive.QuerySelector(".pane-tree__indicator"));
        Assert.Empty(tree.FindAll("[aria-label=Projects]"));
    }

    [Theory]
    [InlineData("Inbox", "true", "Always checked.")]
    [InlineData("Spam", "false", "Not supported.")]
    public async Task UnavailableItemsAreDisabledAndExplainWhy(string label, string isChecked, string description)
    {
        // Arrange
        await using var ui = CreateContext();

        // Act
        var tree = RenderUnavailableTree(ui, []);

        // Assert
        var item = Item(tree, label);
        Assert.Equal(isChecked, item.GetAttribute("aria-checked"));
        Assert.Equal("true", item.GetAttribute("aria-disabled"));
        Assert.Equal(description, item.GetAttribute("aria-description"));
    }

    [Theory]
    [InlineData("Inbox", false)]
    [InlineData("Inbox", true)]
    [InlineData("Spam", false)]
    [InlineData("Spam", true)]
    public async Task ShowsCheckedDescendantsEvenWhenCollapsedAndDoesNotToggleUnavailableItems(string label, bool keyboard)
    {
        // Arrange
        await using var ui = CreateContext();
        var changes = new List<PaneTreeCheckChange>();
        var tree = RenderUnavailableTree(ui, changes);

        // Act
        await (keyboard ? Key(tree, label, " ") : Item(tree, label).QuerySelector(".pane-tree__check")!.ClickAsync(new()));

        // Assert
        Assert.Empty(changes);
    }

    [Fact]
    public async Task FilterRevealsMatchingAncestors()
    {
        // Arrange
        await using var ui = CreateContext();
        var tree = RenderFilterTree(ui);

        // Act
        await tree.Find("input").InputAsync(" PROJECT ");

        // Assert
        Assert.Equal(["Archive", "Projects"], Labels(tree));
        Assert.Equal("1", Item(tree, "Archive").GetAttribute("aria-setsize"));
    }

    [Fact]
    public async Task FilterWithoutMatchesSaysSo()
    {
        // Arrange
        await using var ui = CreateContext();
        var tree = RenderFilterTree(ui);

        // Act
        await tree.Find("input").InputAsync("missing");

        // Assert
        Assert.Empty(Labels(tree));
        Assert.Equal("No matching items.", tree.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task FilterRevealsMatchingAncestorsAndRestoresExpansionWhenCleared()
    {
        // Arrange
        await using var ui = CreateContext();
        var tree = RenderFilterTree(ui);
        await tree.Find("input").InputAsync(" PROJECT ");

        // Act
        await tree.Find("input").InputAsync("");

        // Assert
        Assert.Equal(["Archive", "Other"], Labels(tree));
        Assert.Equal("false", Item(tree, "Archive").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task LazyBranchDoesNotLoadUntilExpanded()
    {
        // Arrange
        await using var ui = CreateContext();
        var calls = new List<string>();

        // Act
        var tree = RenderLazyTree(ui, new(), calls);

        // Assert
        Assert.Empty(calls);
        Assert.Null(tree.Find("[role=tree]").GetAttribute("aria-multiselectable"));
        Assert.Null(Item(tree, "Lazy").GetAttribute("aria-checked"));
    }

    [Fact]
    public async Task ExpandingALazyBranchShowsThatItIsLoading()
    {
        // Arrange
        await using var ui = CreateContext();
        var tree = RenderLazyTree(ui, new(TaskCreationOptions.RunContinuationsAsynchronously), []);

        // Act
        await Key(tree, "Lazy", "ArrowRight");

        // Assert
        tree.WaitForAssertion(() => Assert.Equal("true", Item(tree, "Lazy").GetAttribute("aria-busy")));
        Assert.Equal("Loading children...", tree.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task LoadedLazyChildrenShowTheirCheckedState()
    {
        // Arrange
        await using var ui = CreateContext();
        var pending = new TaskCompletionSource<IReadOnlyList<PaneTreeNode>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tree = RenderLazyTree(ui, pending, []);
        await Key(tree, "Lazy", "ArrowRight");
        tree.WaitForState(() => Item(tree, "Lazy").GetAttribute("aria-busy") == "true");

        // Act
        pending.SetResult([new("loaded", "Loaded") { Checkable = true }]);

        // Assert
        tree.WaitForAssertion(() => Assert.Equal("true", Item(tree, "Loaded").GetAttribute("aria-checked")));
        Assert.Equal("true", tree.Find("[role=tree]").GetAttribute("aria-multiselectable"));
        Assert.Null(Item(tree, "Lazy").GetAttribute("aria-busy"));
    }

    [Fact]
    public async Task LazyBranchLoadsOnlyWhenExpandedAndReusesItsChildren()
    {
        // Arrange
        await using var ui = CreateContext();
        var pending = new TaskCompletionSource<IReadOnlyList<PaneTreeNode>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var tree = RenderLazyTree(ui, pending, calls);
        await Key(tree, "Lazy", "ArrowRight");
        pending.SetResult([new("loaded", "Loaded") { Checkable = true }]);
        tree.WaitForState(() => tree.FindAll("[role=treeitem][aria-label='Loaded']").Count == 1);
        await Key(tree, "Lazy", "ArrowLeft");

        // Act
        await Key(tree, "Lazy", "ArrowRight");

        // Assert
        Assert.Equal(["Lazy", "Loaded"], Labels(tree));
        Assert.Equal("lazy", Assert.Single(calls));
    }

    [Fact]
    public async Task CheckedLazyBranchStartsOpenAndShowsALoadFailure()
    {
        // Arrange
        await using var ui = CreateContext();
        var calls = 0;

        // Act
        var tree = RenderFailingLazyTree(ui, () => ++calls);

        // Assert
        tree.WaitForAssertion(() => Assert.Contains("Could not load children.", Item(tree, "Lazy").TextContent));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CheckedLazyBranchStartsOpenAndLoadFailureCanBeRetried()
    {
        // Arrange
        await using var ui = CreateContext();
        var calls = 0;
        var tree = RenderFailingLazyTree(ui, () => ++calls);
        tree.WaitForState(() => Item(tree, "Lazy").TextContent.Contains("Could not load children.", StringComparison.Ordinal));
        await Key(tree, "Lazy", "ArrowLeft");

        // Act
        await Key(tree, "Lazy", "ArrowRight");

        // Assert
        tree.WaitForAssertion(() => Assert.Equal(["Lazy", "Child"], Labels(tree)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TheFirstItemStartsWithRovingFocus()
    {
        // Arrange
        await using var ui = CreateContext();

        // Act
        var tree = RenderFocusTree(ui, []);

        // Assert
        Assert.Equal("Archive", ActiveLabel(tree));
    }

    [Theory]
    [InlineData("", "Archive:ArrowRight", "Archive", 0)]
    [InlineData("Archive:ArrowRight", "Archive:ArrowRight", "Projects", 1)]
    [InlineData("Archive:ArrowRight|Archive:ArrowRight", "Projects:ArrowDown", "Other", 2)]
    [InlineData("Archive:ArrowRight|Archive:ArrowRight|Projects:ArrowDown", "Other:ArrowUp", "Projects", 3)]
    [InlineData("Archive:ArrowRight|Archive:ArrowRight", "Projects:ArrowLeft", "Archive", 2)]
    public async Task ArrowKeysMoveRovingFocusAndSpaceTogglesOnlyTheFocusedItem(string before, string press, string active, int focusMoves)
    {
        // Arrange
        await using var ui = CreateContext();
        var tree = RenderFocusTree(ui, []);
        foreach (var step in before.Split('|', StringSplitOptions.RemoveEmptyEntries))
            await Press(tree, step);

        // Act
        await Press(tree, press);

        // Assert
        Assert.Equal(active, ActiveLabel(tree));
        Assert.Equal(focusMoves, ui.JSInterop.Invocations.Count(invocation => invocation.Identifier == "focusActive"));
    }

    [Fact]
    public async Task SpaceTogglesOnlyTheFocusedItem()
    {
        // Arrange
        await using var ui = CreateContext();
        var changes = new List<PaneTreeCheckChange>();
        var tree = RenderFocusTree(ui, changes);
        await Key(tree, "Archive", "ArrowRight");
        await Key(tree, "Archive", "ArrowRight");

        // Act
        await Key(tree, "Projects", " ");

        // Assert
        Assert.Equal(new PaneTreeCheckChange("projects", true), Assert.Single(changes));
    }

    [Fact]
    public async Task ArrowLeftOnAnExpandedRootCollapsesIt()
    {
        // Arrange
        await using var ui = CreateContext();
        var tree = RenderFocusTree(ui, []);
        await Key(tree, "Archive", "ArrowRight");

        // Act
        await Key(tree, "Archive", "ArrowLeft");

        // Assert
        Assert.Equal(["Archive", "Other"], Labels(tree));
    }

    private static IRenderedComponent<PaneTree> RenderArchiveTree(BunitContext ui, List<PaneTreeCheckChange> changes)
    {
        var checkedKeys = new HashSet<string>();
        return ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [Archive])
            .Add(t => t.CheckedKeys, checkedKeys)
            .Add(t => t.OnCheckChanged, change =>
            {
                changes.Add(change);
                if (change.Checked)
                    checkedKeys.Add(change.Key);
                else
                    checkedKeys.Remove(change.Key);
            }));
    }

    private static IRenderedComponent<PaneTree> RenderUnavailableTree(BunitContext ui, List<PaneTreeCheckChange> changes) =>
        ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [
                Archive,
                new("inbox", "Inbox") { LockedChecked = true },
                new("spam", "Spam") { Checkable = true, DisabledReason = "Not supported." }
            ])
            .Add(t => t.CheckedKeys, new HashSet<string> { "projects" })
            .Add(t => t.OnCheckChanged, changes.Add));

    private static IRenderedComponent<PaneTree> RenderFilterTree(BunitContext ui) =>
        ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [Archive, new("other", "Other")]));

    private static IRenderedComponent<PaneTree> RenderLazyTree(BunitContext ui,
        TaskCompletionSource<IReadOnlyList<PaneTreeNode>> pending, List<string> calls) =>
        ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [new PaneTreeNode("lazy", "Lazy") { HasUnloadedChildren = true }])
            .Add(t => t.CheckedKeys, new HashSet<string> { "loaded" })
            .Add(t => t.LoadChildren, (node, _) =>
            {
                calls.Add(node.Key);
                return pending.Task;
            }));

    private static IRenderedComponent<PaneTree> RenderFailingLazyTree(BunitContext ui, Func<int> call) =>
        ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [new PaneTreeNode("lazy", "Lazy") { HasUnloadedChildren = true, Checkable = true }])
            .Add(t => t.CheckedKeys, new HashSet<string> { "lazy" })
            .Add(t => t.LoadChildren, (_, _) => call() == 1
                ? Task.FromException<IReadOnlyList<PaneTreeNode>>(new InvalidOperationException("Unavailable"))
                : Task.FromResult<IReadOnlyList<PaneTreeNode>>([new("child", "Child")])));

    private static IRenderedComponent<PaneTree> RenderFocusTree(BunitContext ui, List<PaneTreeCheckChange> changes) =>
        ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [Archive, new("other", "Other")])
            .Add(t => t.OnCheckChanged, changes.Add));

    private static Task Press(IRenderedComponent<PaneTree> tree, string step)
    {
        var parts = step.Split(':', 2);
        return Key(tree, parts[0], parts[1]);
    }

    private static string? ActiveLabel(IRenderedComponent<PaneTree> tree) =>
        tree.Find("[role=treeitem][tabindex='0']").GetAttribute("aria-label");

    private static BunitContext CreateContext()
    {
        var ui = new BunitContext();
        var module = ui.JSInterop.SetupModule("./_content/TayOs.Panes/pane-tree.js");
        module.SetupVoid("connect", _ => true).SetVoidResult();
        module.SetupVoid("focusActive", _ => true).SetVoidResult();
        return ui;
    }

    private static IElement Item(IRenderedComponent<PaneTree> tree, string label) =>
        tree.Find($"[role=treeitem][aria-label='{label}']");

    private static Task Key(IRenderedComponent<PaneTree> tree, string label, string key) =>
        Item(tree, label).KeyDownAsync(new KeyboardEventArgs { Key = key });

    private static string[] Labels(IRenderedComponent<PaneTree> tree) =>
        tree.FindAll("[role=treeitem]").Select(item => item.GetAttribute("aria-label")!).ToArray();
}
