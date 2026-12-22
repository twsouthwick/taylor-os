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
    public async Task ExpandsAndCollapsesWithoutCheckingChildren()
    {
        await using var ui = CreateContext();
        var checkedKeys = new HashSet<string>();
        var changes = new List<PaneTreeCheckChange>();
        var tree = ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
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

        var root = tree.Find("[role=tree]");
        Assert.Equal("Folders", root.GetAttribute("aria-label"));
        Assert.Equal("true", root.GetAttribute("aria-multiselectable"));
        Assert.Equal("false", Item(tree, "Archive").GetAttribute("aria-expanded"));
        Assert.Single(tree.FindAll("[role=treeitem]"));

        await Item(tree, "Archive").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());
        Assert.Equal("true", Item(tree, "Archive").GetAttribute("aria-expanded"));
        Assert.Equal("2", Item(tree, "Projects").GetAttribute("aria-level"));
        Assert.Equal("0", Item(tree, "Projects").QuerySelector(".pane-tree__count")!.TextContent);

        await Item(tree, "Archive").QuerySelector(".pane-tree__check")!.ClickAsync(new());
        Assert.Equal(new PaneTreeCheckChange("archive", true), Assert.Single(changes));
        Assert.Equal("true", Item(tree, "Archive").GetAttribute("aria-checked"));
        Assert.Equal("false", Item(tree, "Projects").GetAttribute("aria-checked"));

        await Item(tree, "Archive").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());
        Assert.Equal("false", Item(tree, "Archive").GetAttribute("aria-expanded"));
        Assert.Single(tree.FindAll("[role=treeitem]"));
        Assert.Single(changes);
    }

    [Fact]
    public async Task ShowsCheckedDescendantsEvenWhenCollapsedAndDoesNotToggleUnavailableItems()
    {
        await using var ui = CreateContext();
        var changes = new List<PaneTreeCheckChange>();
        var tree = ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [
                Archive,
                new("inbox", "Inbox") { LockedChecked = true },
                new("spam", "Spam") { Checkable = true, DisabledReason = "Not supported." }
            ])
            .Add(t => t.CheckedKeys, new HashSet<string> { "projects" })
            .Add(t => t.OnCheckChanged, changes.Add));

        Assert.Equal("true", Item(tree, "Archive").GetAttribute("aria-expanded"));
        Assert.Equal("true", Item(tree, "Projects").GetAttribute("aria-checked"));
        await Key(tree, "Archive", "ArrowLeft");
        var archive = Item(tree, "Archive");
        Assert.Equal("false", archive.GetAttribute("aria-expanded"));
        Assert.Equal("false", archive.GetAttribute("aria-checked"));
        Assert.Contains("Contains checked items.", archive.GetAttribute("aria-description"));
        Assert.NotNull(archive.QuerySelector(".pane-tree__indicator"));
        Assert.Empty(tree.FindAll("[aria-label=Projects]"));

        var inbox = Item(tree, "Inbox");
        Assert.Equal("true", inbox.GetAttribute("aria-checked"));
        Assert.Equal("true", inbox.GetAttribute("aria-disabled"));
        Assert.Equal("Always checked.", inbox.GetAttribute("aria-description"));
        await inbox.QuerySelector(".pane-tree__check")!.ClickAsync(new());
        await Key(tree, "Inbox", " ");

        var spam = Item(tree, "Spam");
        Assert.Equal("false", spam.GetAttribute("aria-checked"));
        Assert.Equal("true", spam.GetAttribute("aria-disabled"));
        Assert.Equal("Not supported.", spam.GetAttribute("aria-description"));
        await spam.QuerySelector(".pane-tree__check")!.ClickAsync(new());
        await Key(tree, "Spam", " ");
        Assert.Empty(changes);
    }

    [Fact]
    public async Task FilterRevealsMatchingAncestorsAndRestoresExpansionWhenCleared()
    {
        await using var ui = CreateContext();
        var tree = ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [Archive, new("other", "Other")]));

        Assert.Equal(["Archive", "Other"], Labels(tree));
        await tree.Find("input").InputAsync(" PROJECT ");
        Assert.Equal(["Archive", "Projects"], Labels(tree));
        Assert.Equal("1", Item(tree, "Archive").GetAttribute("aria-setsize"));
        await tree.Find("input").InputAsync("missing");
        Assert.Empty(Labels(tree));
        Assert.Equal("No matching items.", tree.Find("[role=status]").TextContent);
        await tree.Find("input").InputAsync("");
        Assert.Equal(["Archive", "Other"], Labels(tree));
        Assert.Equal("false", Item(tree, "Archive").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task LazyBranchLoadsOnlyWhenExpandedAndReusesItsChildren()
    {
        await using var ui = CreateContext();
        var pending = new TaskCompletionSource<IReadOnlyList<PaneTreeNode>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var tree = ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [new PaneTreeNode("lazy", "Lazy") { HasUnloadedChildren = true }])
            .Add(t => t.CheckedKeys, new HashSet<string> { "loaded" })
            .Add(t => t.LoadChildren, (node, _) =>
            {
                calls.Add(node.Key);
                return pending.Task;
            }));

        Assert.Empty(calls);
        Assert.Null(tree.Find("[role=tree]").GetAttribute("aria-multiselectable"));
        Assert.Null(Item(tree, "Lazy").GetAttribute("aria-checked"));
        await Key(tree, "Lazy", "ArrowRight");
        tree.WaitForAssertion(() => Assert.Equal("true", Item(tree, "Lazy").GetAttribute("aria-busy")));
        Assert.Equal("Loading children...", tree.Find("[role=status]").TextContent);

        pending.SetResult([new("loaded", "Loaded") { Checkable = true }]);
        tree.WaitForAssertion(() => Assert.Equal("true", Item(tree, "Loaded").GetAttribute("aria-checked")));
        Assert.Equal("true", tree.Find("[role=tree]").GetAttribute("aria-multiselectable"));
        Assert.Null(Item(tree, "Lazy").GetAttribute("aria-busy"));
        await Key(tree, "Lazy", "ArrowLeft");
        await Key(tree, "Lazy", "ArrowRight");
        Assert.Equal(["Lazy", "Loaded"], Labels(tree));
        Assert.Equal("lazy", Assert.Single(calls));
    }

    [Fact]
    public async Task CheckedLazyBranchStartsOpenAndLoadFailureCanBeRetried()
    {
        await using var ui = CreateContext();
        var calls = 0;
        var tree = ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [new PaneTreeNode("lazy", "Lazy") { HasUnloadedChildren = true, Checkable = true }])
            .Add(t => t.CheckedKeys, new HashSet<string> { "lazy" })
            .Add(t => t.LoadChildren, (_, _) => ++calls == 1
                ? Task.FromException<IReadOnlyList<PaneTreeNode>>(new InvalidOperationException("Unavailable"))
                : Task.FromResult<IReadOnlyList<PaneTreeNode>>([new("child", "Child")])));

        tree.WaitForAssertion(() => Assert.Contains("Could not load children.", Item(tree, "Lazy").TextContent));
        Assert.Equal(1, calls);
        await Key(tree, "Lazy", "ArrowLeft");
        await Key(tree, "Lazy", "ArrowRight");
        tree.WaitForAssertion(() => Assert.Equal(["Lazy", "Child"], Labels(tree)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ArrowKeysMoveRovingFocusAndSpaceTogglesOnlyTheFocusedItem()
    {
        await using var ui = CreateContext();
        var changes = new List<PaneTreeCheckChange>();
        var tree = ui.Render<PaneTree>(p => p.Add(t => t.Label, "Folders")
            .Add(t => t.Nodes, [Archive, new("other", "Other")])
            .Add(t => t.OnCheckChanged, changes.Add));

        AssertActive("Archive");
        await Key(tree, "Archive", "ArrowRight");
        AssertActive("Archive");
        await Key(tree, "Archive", "ArrowRight");
        AssertActive("Projects");
        await Key(tree, "Projects", " ");
        Assert.Equal(new PaneTreeCheckChange("projects", true), Assert.Single(changes));
        await Key(tree, "Projects", "ArrowDown");
        AssertActive("Other");
        await Key(tree, "Other", "ArrowUp");
        AssertActive("Projects");
        await Key(tree, "Projects", "ArrowLeft");
        AssertActive("Archive");
        await Key(tree, "Archive", "ArrowLeft");
        Assert.Equal(["Archive", "Other"], Labels(tree));
        Assert.Equal(4, ui.JSInterop.VerifyInvoke("focusActive", 4).Count);

        void AssertActive(string label) =>
            Assert.Equal(label, tree.Find("[role=treeitem][tabindex='0']").GetAttribute("aria-label"));
    }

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
