using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using TayOs.Components.Panes.Agents;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Tests.Agents;

[Trait("Category", "Unit")]
public sealed class AgentTreeTests
{
    private const string Module = "./_content/TayOs.Panes/agent-tree.js";

    [Fact]
    public async Task DrawsEveryStatusAndFiveSubagentLevelsWithReasonsSourcesAndOutlineLabels()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var data = AgentTrees.ForPrivate(card, Agents(card)) with { OnEdit = EventCallback.Factory.Create<Guid>(this, _ => { }) };

        // Act
        var tree = Render(ui, data);

        // Assert
        var root = tree.Find("[role=tree]");
        Assert.Equal("Agent tree for Weekly review", root.GetAttribute("aria-label"));
        var items = tree.FindAll("[role=treeitem]");
        Assert.Equal(["1", "2", "3", "4", "5", "6", "4", "2", "2"], items.Select(item => item.GetAttribute("aria-level")));
        Assert.All(items.Skip(1), item => Assert.Equal("group", item.ParentElement!.GetAttribute("role")));

        var weekly = Item(tree, "Weekly review");
        Assert.Equal("true", weekly.GetAttribute("aria-expanded"));
        Assert.Equal("Needs review", Status(weekly));
        Assert.Contains("Private agent, Revision 4", weekly.QuerySelector(".agent-tree__facts")!.TextContent);
        Assert.Contains("Sources: Mail: Inbox", Details(weekly));
        Assert.Contains("A subagent needs review", Details(weekly));
        Assert.Equal("Root agent", Own(weekly, ".agent-tree__outline"));
        // The accessible name includes the status as text, not only the badge colour.
        var labelled = weekly.GetAttribute("aria-labelledby")!.Split(' ');
        Assert.Equal("Needs review", tree.Find($"#{labelled[2]}").TextContent.Trim());

        var deepest = Item(tree, "Level five");
        Assert.Null(deepest.GetAttribute("aria-expanded"));
        Assert.Equal("Current", Status(deepest));
        Assert.Equal("Subagent level 5, 1 of 1 in Level four", Own(deepest, ".agent-tree__outline"));
        Assert.Contains("No sources", Details(deepest));
        Assert.Empty(deepest.QuerySelectorAll(".agent-tree__edit"));

        var update = Item(tree, "Mail triage");
        Assert.Equal("Update available", Status(update));
        Assert.Equal("update-available", update.GetAttribute("data-status"));
        Assert.Contains("A newer revision of this agent is saved", Details(update));
        Assert.Contains("Private agent, Revision 2", update.QuerySelector(".agent-tree__facts")!.TextContent);

        var builtIn = Item(tree, "News digest");
        Assert.Equal("Needs review", Status(builtIn));
        Assert.Contains("Built-in agent, Version 3", builtIn.QuerySelector(".agent-tree__facts")!.TextContent);
        Assert.Contains("Built-in version 3 is no longer installed or has changed", Details(builtIn));
        Assert.Contains("Sources: Feeds: Tech news", Details(builtIn));

        var archived = Item(tree, "Unavailable agent (archived_helper)");
        Assert.Contains("archived or its pinned revision is unavailable", Details(archived));
        Assert.Contains("A subagent needs review", Details(Item(tree, "Level one")));

        // Needs review passes up through every parent, but an update shows only on the outdated pin.
        Assert.Equal("Needs review", Status(Item(tree, "Level one")));
        Assert.Equal("Needs review", Status(Item(tree, "Level two")));
        var holder = Item(tree, "Level three");
        Assert.Equal("Current", Status(holder));
        Assert.Empty(holder.QuerySelectorAll(":scope > .agent-tree__node .agent-tree__edit"));
        var outdated = Item(tree, "Level four");
        Assert.Equal("Update available", Status(outdated));
        Assert.DoesNotContain("newer revision", Details(Item(tree, "Level two")));
        Assert.DoesNotContain("newer revision", Details(weekly));

        // The root holds no pin, so its problems are fixed from the nodes below it.
        Assert.Empty(weekly.QuerySelectorAll(":scope > .agent-tree__node .agent-tree__edit"));
        // Only the focused node's editor button is a Tab stop.
        Assert.Equal("-1", builtIn.QuerySelector(".agent-tree__edit")!.GetAttribute("tabindex"));
    }

    [Theory]
    [InlineData("News digest", "Weekly review")]
    [InlineData("Level four", "Level three", "level_one", "level_two", "level_three")]
    public async Task AnEditorButtonOpensTheAgentThatHoldsThePin(string node, string holder, params string[] holderPath)
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var edits = new List<Guid>();
        var card = Card();
        var tree = Render(ui, AgentTrees.ForPrivate(card, Agents(card)) with
        {
            OnEdit = EventCallback.Factory.Create<Guid>(this, edits.Add),
        });
        var edit = Item(tree, node).QuerySelector(":scope > .agent-tree__node .agent-tree__edit")!;

        // Act
        await edit.ClickAsync(new());

        // Assert
        Assert.Equal($"Open editor for {holder}", edit.GetAttribute("aria-label"));
        Assert.Equal([holderPath.Length == 0 ? card.Draft.Id!.Value : Id(card, holderPath)], edits);
    }

    [Fact]
    public async Task AnArchivedPinExplainsItselfBeforeItsSubagentsProblems()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var missing = new AgentSubagentState(new("gone", "Gone.", "news.digest", "1") { BuiltInFingerprint = "old" }, null,
            AgentSubagentStatus.NeedsReview, []) { Unavailable = true };
        var archived = new AgentSubagentState(new("helper", "Helps.", $"private:{Guid.NewGuid()}", "2"), "Helper",
            AgentSubagentStatus.NeedsReview, [missing]) { Unavailable = true };
        var draft = new PrivateAgentDraft(Guid.NewGuid(), 1, "Parent", "Delegate.", []);
        PrivateAgentCard card = new(draft, false, []) { Subagents = [archived] };

        // Act
        var tree = Render(ui, AgentTrees.ForPrivate(card, [card]));

        // Assert
        var reason = Item(tree, "Helper").QuerySelector(":scope > .agent-tree__node .agent-tree__reason")!.TextContent;
        Assert.StartsWith("This agent is archived or its pinned revision is unavailable.", reason, StringComparison.Ordinal);
        Assert.Contains("A subagent needs review.", reason);
    }

    [Fact]
    public async Task ClickingOrActivatingABranchOpensAndClosesIt()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var tree = Render(ui, AgentTrees.ForPrivate(card, Agents(card)));

        // Act
        await Item(tree, "Level one").ClickAsync(new());

        // Assert
        Assert.Equal("false", Item(tree, "Level one").GetAttribute("aria-expanded"));
        Assert.Equal("true", Item(tree, "Weekly review").GetAttribute("aria-expanded"));
        Assert.Equal("0", Item(tree, "Level one").GetAttribute("tabindex"));
    }

    [Fact]
    public async Task ClickingAClosedBranchOpensIt()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var tree = Render(ui, AgentTrees.ForPrivate(card, Agents(card)));
        await Item(tree, "Level one").ClickAsync(new());

        // Act
        await Item(tree, "Level one").ClickAsync(new());

        // Assert
        Assert.Equal("true", Item(tree, "Level one").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task RestoringASelectionInsideACollapsedBranchShowsAndFocusesIt()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var data = AgentTrees.ForPrivate(card, Agents(card));
        var tree = Render(ui, data);
        await Item(tree, "Level one").ClickAsync(new());

        // Act
        var visibleBeforeSelection = tree.FindAll("[role=treeitem]").Select(Title).ToArray();
        tree.Render(parameters => parameters.Add(c => c.Model, data with { Selected = data.Root.Children[0].Children[0].Key }));

        // Assert
        Assert.DoesNotContain("Level two", visibleBeforeSelection);
        Assert.Equal("true", Item(tree, "Level one").GetAttribute("aria-expanded"));
        Assert.Equal("0", Item(tree, "Level two").GetAttribute("tabindex"));
    }

    [Fact]
    public async Task RenderingTheSameSelectionAgainKeepsABranchTheUserClosedClosed()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var data = AgentTrees.ForPrivate(card, Agents(card));
        var selected = data with { Selected = data.Root.Children[0].Children[0].Key };
        var tree = Render(ui, data);
        await Item(tree, "Level one").ClickAsync(new());
        tree.Render(parameters => parameters.Add(c => c.Model, selected));
        tree.Render(parameters => parameters.Add(c => c.Model, selected));
        await Item(tree, "Level one").ClickAsync(new());

        // Act
        tree.Render(parameters => parameters.Add(c => c.Model, selected));

        // Assert
        Assert.Equal("false", Item(tree, "Level one").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task OnlyTheRootIsATabStopAtFirst()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();

        // Act
        var tree = Render(ui, AgentTrees.ForPrivate(card, Agents(card)));

        // Assert
        Assert.Equal("0", Item(tree, "Weekly review").GetAttribute("tabindex"));
        Assert.Single(tree.FindAll("[role=treeitem][tabindex='0']"));
    }

    // Each setup step is "Title>Key".
    [Theory]
    [InlineData("Level one", "Weekly review", "ArrowDown")]
    [InlineData("Mail triage", "Level one", "ArrowDown", "Weekly review>ArrowDown", "Level one>ArrowLeft")]
    [InlineData("Weekly review", "Mail triage", "ArrowLeft", "Weekly review>ArrowDown", "Level one>ArrowLeft", "Level one>ArrowDown")]
    [InlineData("News digest", "Weekly review", "End")]
    [InlineData("Weekly review", "News digest", "Home", "Weekly review>End")]
    [InlineData("Level two", "Level one", "ArrowRight", "Weekly review>ArrowDown")]
    public async Task ArrowKeysMoveFocusAndExpandOrCollapseNodes(string expected, string node, string key, params string[] setup)
    {
        // Arrange
        await using var ui = CreateContext(out var module);
        var card = Card();
        var tree = Render(ui, AgentTrees.ForPrivate(card, Agents(card)));
        await Keys(tree, setup);

        // Act
        await Key(tree, node, key);

        // Assert
        Assert.Equal("0", Item(tree, expected).GetAttribute("tabindex"));
        Assert.Single(tree.FindAll("[role=treeitem][tabindex='0']"));
        Assert.Contains(module.Invocations, invocation => invocation.Identifier == "focusActive");
    }

    [Fact]
    public async Task ArrowLeftCollapsesAnOpenBranchAndSaysHowManySubagentsAreHidden()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var tree = Render(ui, AgentTrees.ForPrivate(card, Agents(card)));
        await Keys(tree, ["Weekly review>ArrowDown"]);

        // Act
        await Key(tree, "Level one", "ArrowLeft");

        // Assert
        var collapsed = Item(tree, "Level one");
        Assert.Equal("false", collapsed.GetAttribute("aria-expanded"));
        Assert.Contains("Collapsed: 5 subagents hidden.", Details(collapsed));
        Assert.DoesNotContain(tree.FindAll("[role=treeitem]"), item => Title(item) == "Level two");
    }

    [Fact]
    public async Task ArrowRightExpandsACollapsedBranch()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var tree = Render(ui, AgentTrees.ForPrivate(card, Agents(card)));
        await Keys(tree, ["Weekly review>ArrowDown", "Level one>ArrowLeft"]);

        // Act
        await Key(tree, "Level one", "ArrowRight");

        // Assert
        Assert.Equal("true", Item(tree, "Level one").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task ClickingTheChevronCollapsesTheBranchAndMovesHiddenFocusToIt()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var tree = Render(ui, AgentTrees.ForPrivate(card, Agents(card)));
        await Keys(tree, ["Weekly review>ArrowDown", "Level one>ArrowRight"]);

        // Act
        await Item(tree, "Weekly review").QuerySelector(".agent-tree__chevron")!.ClickAsync(new());

        // Assert
        Assert.Equal("false", Item(tree, "Weekly review").GetAttribute("aria-expanded"));
        Assert.Single(tree.FindAll("[role=treeitem]"));
        Assert.Equal("0", Item(tree, "Weekly review").GetAttribute("tabindex"));
    }

    [Fact]
    public async Task EnterOpensACollapsedBranch()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var tree = Render(ui, AgentTrees.ForPrivate(card, Agents(card)));
        await Item(tree, "Weekly review").QuerySelector(".agent-tree__chevron")!.ClickAsync(new());

        // Act
        await Key(tree, "Weekly review", "Enter");

        // Assert
        Assert.Equal(9, tree.FindAll("[role=treeitem]").Count);
    }

    [Fact]
    public async Task ABuiltInAgentIsOneNodeWithItsSelectedSources()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = new BuiltInAgentCard("plugin.brief", "2", "Brief", "Summarize sources.",
            [
                new("plugin.feed", "Feed reader", "Read feed.", true, [new("feed-1", "Selected feed")]),
                new("plugin.mail", "Mail", "Read mail.", false, [new("inbox", "Inbox")]),
            ], 1);

        // Act
        var tree = Render(ui, AgentTrees.ForBuiltIn(card, new Dictionary<string, string> { ["plugin.feed"] = "feed-1" }));

        // Assert
        var node = Assert.Single(tree.FindAll("[role=treeitem]"));
        Assert.Null(node.GetAttribute("aria-expanded"));
        Assert.Equal("Brief", Title(node));
        Assert.Equal("Current", Status(node));
        Assert.Contains("Built-in agent, Version 2", node.TextContent);
        Assert.Contains("Sources: Feed reader: Selected feed; Mail: Not selected", Details(node));
        Assert.Empty(node.QuerySelectorAll(".agent-tree__reason, .agent-tree__edit"));
    }

    [Fact]
    public async Task APrivateAgentWithoutSubagentsIsOneCurrentNode()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var draft = new PrivateAgentDraft(Guid.NewGuid(), 1, "Solo", "Work alone.", []);
        PrivateAgentCard card = new(draft, false, []);

        // Act
        var tree = Render(ui, AgentTrees.ForPrivate(card, [card]));

        // Assert
        var node = Assert.Single(tree.FindAll("[role=treeitem]"));
        Assert.Equal("Current", Status(node));
        Assert.Contains("No sources", Details(node));
    }

    [Fact]
    public async Task NoEditorButtonWhenTheAgentHoldingThePinIsArchivedOrMissing()
    {
        // Arrange
        await using var ui = CreateContext(out _);
        var card = Card();
        var levelOne = Agents(card).Single(agent => agent.Draft.Title == "Level one");

        // Act
        var tree = Render(ui, AgentTrees.ForPrivate(card with { Archived = true }, [levelOne with { Archived = true }]) with
        {
            OnEdit = EventCallback.Factory.Create<Guid>(this, _ => { }),
        });

        // Assert
        Assert.Empty(tree.FindAll(".agent-tree__edit"));
    }

    private static PrivateAgentCard Card()
    {
        static AgentSubagentState Private(string function, string? title, int revision, AgentSubagentStatus status,
            params AgentSubagentState[] children) =>
            new(new(function, $"Does {function}.", $"private:{Guid.NewGuid()}", revision.ToString()), title, status, children);

        var levelTwo = Private("level_two", "Level two", 1, AgentSubagentStatus.NeedsReview,
            Private("level_three", "Level three", 1, AgentSubagentStatus.Current,
                Private("level_four", "Level four", 1, AgentSubagentStatus.UpdateAvailable,
                    Private("level_five", "Level five", 1, AgentSubagentStatus.Current))),
            Private("archived_helper", null, 1, AgentSubagentStatus.NeedsReview) with { Unavailable = true });
        var levelOne = Private("level_one", "Level one", 1, AgentSubagentStatus.NeedsReview, levelTwo);
        var mail = Private("mail_triage", "Mail triage", 2, AgentSubagentStatus.UpdateAvailable);
        var news = new AgentSubagentState(new("news_digest", "Summarizes news.", "news.digest", "3") { BuiltInFingerprint = "abc" },
            "News digest", AgentSubagentStatus.NeedsReview, []) { Unavailable = true };
        var draft = new PrivateAgentDraft(Guid.NewGuid(), 4, "Weekly review", "Review the week.", []);
        return new(draft, false, [])
        {
            Subagents = [levelOne, mail, news],
            ApprovalNodes =
            [
                new("root", "Weekly review", "4", [new("mail.read", "Mail", "Inbox")]),
                new("root/news_digest", "News digest", "3", [new("feeds.read", "Feeds", "Tech news")]),
            ],
        };
    }

    // Every non-archived private agent in the tree, as the catalog would list it.
    private static List<PrivateAgentCard> Agents(PrivateAgentCard card)
    {
        var agents = new List<PrivateAgentCard> { card };
        void Add(IEnumerable<AgentSubagentState> pins)
        {
            foreach (var pin in pins.Where(pin => pin.Reference.BuiltInFingerprint is null && !pin.Unavailable))
            {
                agents.Add(new(new(Guid.Parse(pin.Reference.AgentId["private:".Length..]), 1, pin.Title!, "", []), false, []));
                Add(pin.Subagents);
            }
        }
        Add(card.Subagents);
        return agents;
    }

    private static Guid Id(PrivateAgentCard card, params string[] path)
    {
        var pins = card.Subagents;
        AgentSubagentState? pin = null;
        foreach (var name in path)
        {
            pin = pins.Single(candidate => candidate.Reference.FunctionName == name);
            pins = pin.Subagents;
        }
        return Guid.Parse(pin!.Reference.AgentId["private:".Length..]);
    }

    private static BunitContext CreateContext(out BunitJSModuleInterop module)
    {
        var ui = new BunitContext();
        module = ui.JSInterop.SetupModule(Module);
        module.SetupVoid("connect", _ => true).SetVoidResult();
        module.SetupVoid("focusActive", _ => true).SetVoidResult();
        return ui;
    }

    private static IRenderedComponent<AgentTree> Render(BunitContext ui, AgentTreeData data) =>
        ui.Render<AgentTree>(parameters => parameters
            .Add(c => c.Context, new([], null, default, default))
            .Add(c => c.Model, data));

    private static Task Key(IRenderedComponent<AgentTree> tree, string title, string key) =>
        Item(tree, title).KeyDownAsync(new KeyboardEventArgs { Key = key });

    private static async Task Keys(IRenderedComponent<AgentTree> tree, string[] steps)
    {
        foreach (var step in steps)
        {
            var parts = step.Split('>');
            await Key(tree, parts[0], parts[1]);
        }
    }

    private static IElement Item(IRenderedComponent<AgentTree> tree, string title) =>
        tree.FindAll("[role=treeitem]").First(item => Title(item) == title);

    private static string Title(IElement item) => Own(item, ".agent-tree__title");

    private static string Status(IElement item) => Own(item, ".status-chip");

    private static string Details(IElement item) => Own(item, ".agent-tree__details");

    // Reads the node's own content, not its subagents'.
    private static string Own(IElement item, string selector) =>
        item.QuerySelector($":scope > .agent-tree__node {selector}")!.TextContent.Trim();
}
