using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
using TayOs.Services.Agents;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PrivateAgentTreeTests
{
    [Fact]
    public void ResolveRejectsCyclesByDefinitionKeyEvenAcrossRevisions()
    {
        var oldRoot = Agent();
        var child = Agent(Pin("old_root", oldRoot));
        var root = oldRoot with
        {
            Revision = 2,
            Configuration = oldRoot.Configuration with { Subagents = [Pin("child", child)] }
        };
        using var services = new ServiceCollection().BuildServiceProvider();
        var tree = Tree(services, oldRoot, child);

        Assert.Contains("cycle", Assert.Throws<JobFailedException>(() => tree.Resolve(root)).UserMessage);
        Assert.Contains("cycle", Assert.Throws<JobFailedException>(() =>
            tree.Resolve(Agent(Pin("self", root)) with { Id = root.Id })).UserMessage);
    }

    [Fact]
    public void ResolveBoundsDepthAndDirectChildren()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var nodes = new List<SavedPrivateAgent> { Agent() };
        while (nodes.Count < 7)
        {
            nodes.Add(Agent(Pin("child", nodes[^1])));
        }
        var tree = Tree(services, [.. nodes]);
        Assert.Equal(5, tree.Resolve(nodes[^2]).Descendants().Count());
        Assert.Contains("5 levels", Assert.Throws<JobFailedException>(() => tree.Resolve(nodes[^1])).UserMessage);
        Assert.Equal(1, Assert.Throws<PrivateAgentException>(() =>
            tree.Resolve(Agent(Pin("leaf", nodes[0]), Pin("deep", nodes[^2])), saving: true)).SubagentIndex);

        var children = Enumerable.Range(0, 6).Select(i => Pin($"child_{i}", nodes[0])).ToArray();
        Assert.Equal(5, tree.Resolve(Agent(children[..5])).Subagents.Length);
        Assert.Contains("5 direct subagents", Assert.Throws<JobFailedException>(() => tree.Resolve(Agent(children))).UserMessage);
        Assert.Contains("already used", Assert.Throws<JobFailedException>(() => tree.Resolve(Agent(children[0], children[0]))).UserMessage);
        Assert.Equal(5, Assert.Throws<PrivateAgentException>(() => tree.Resolve(Agent(children), saving: true)).SubagentIndex);
        Assert.Equal(1, Assert.Throws<PrivateAgentException>(() => tree.Resolve(Agent(children[0], children[0]), saving: true)).SubagentIndex);
    }

    [Fact]
    public void ResolveCountsEachOccurrenceAndPreservesSiblingOrder()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var leaf = Agent();
        var branch = Agent([.. Enumerable.Range(0, 4).Select(i => Pin($"leaf_{i}", leaf))]);
        var tree = Tree(services, leaf, branch);
        var siblings = new[] { Pin("third", branch), Pin("second", branch), Pin("first", branch), Pin("leaf", leaf) };

        var snapshot = tree.Resolve(Agent(siblings));
        Assert.Equal(16, snapshot.Descendants().Count());
        Assert.Equal(["third", "second", "first", "leaf"], snapshot.Subagents.Select(child => child.FunctionName));
        Assert.Contains("16 subagents", Assert.Throws<JobFailedException>(() =>
            tree.Resolve(Agent([.. siblings, Pin("extra", leaf)]))).UserMessage);
        Assert.Equal(4, Assert.Throws<PrivateAgentException>(() =>
            tree.Resolve(Agent([.. siblings, Pin("extra", leaf)]), saving: true)).SubagentIndex);
    }

    private static SavedPrivateAgent Agent(params PinnedSubagent[] children) =>
        new(Guid.NewGuid(), 1, false, new("Fixture agent", "Do a task.", []) { Subagents = children });

    private static PinnedSubagent Pin(string name, SavedPrivateAgent target) => new(name, "Delegate a task.", target.Key, "1", null, []);

    private static PrivateAgentTree Tree(IServiceProvider services, params SavedPrivateAgent[] agents) =>
        new(new BuiltInAgentCatalog(services), agents.ToDictionary(agent => (agent.Id, agent.Revision)));
}
