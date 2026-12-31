using System.Globalization;
using TayOs.Services.Agents;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class PrivateAgentTreeTests
{
    [Fact]
    public async Task APrivateDraftCannotPinAnUnregisteredBuiltInRevision()
    {
        // Arrange
        await using var host = new AgentUnitHost().Build();
        await using var user = await host.OpenUserAsync();
        var agents = user.Agents.PrivateAgents;
        var draft = new PrivateAgentDraft(null, null, "Root", "Delegate.", [])
        {
            Subagents = [new("helper", "Helps the lead.", AgentUnitHost.Agent.Id, "removed")]
        };

        // Act
        var error = await Record.ExceptionAsync(() => agents.SaveAsync(draft, default));

        // Assert
        Assert.Contains("built-in version", Assert.IsType<PrivateAgentException>(error).Message);
        Assert.Empty((await agents.LoadAsync(default)).Agents);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PinningAnAgentThatPinsAnEarlierRevisionOfItselfIsRejectedAsACycle(bool earlierPin)
    {
        // Arrange
        await using var host = new AgentUnitHost { PrivateAgents = new InMemoryPrivateAgentStore() }.Build();
        await using var user = await host.OpenUserAsync();
        var root = await SaveAsync(user, "Root");
        var child = await SaveAsync(user, "Child", ("old_root", root));
        var other = await SaveAsync(user, "Other");
        var pins = earlierPin ? new[] { Pin("other", other), Pin("child", child) } : [Pin("child", child)];

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.PrivateAgents.SaveAsync(root with { Subagents = pins }, default));

        // Assert
        var rejected = Assert.IsType<PrivateAgentException>(error);
        Assert.Contains("cycle", rejected.Message);
        Assert.Equal(earlierPin ? 1 : 0, rejected.SubagentIndex);
        Assert.Equal(1, Card(await user.Agents.PrivateAgents.LoadAsync(default), "Root").Draft.Revision);
    }

    [Fact]
    public async Task PinningAnEarlierRevisionOfTheSameAgentIsRejectedAsACycle()
    {
        // Arrange
        await using var host = new AgentUnitHost { PrivateAgents = new InMemoryPrivateAgentStore() }.Build();
        await using var user = await host.OpenUserAsync();
        var root = await SaveAsync(user, "Root");

        // Act
        var error = await Record.ExceptionAsync(() => user.Agents.PrivateAgents.SaveAsync(root with { Subagents = [Pin("self", root)] }, default));

        // Assert
        Assert.Contains("cycle", Assert.IsType<PrivateAgentException>(error).Message);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public async Task ATreeCanBeAtMostFiveLevelsBelowItsRoot(int levels, bool saved)
    {
        // Arrange
        await using var host = new AgentUnitHost { PrivateAgents = new InMemoryPrivateAgentStore() }.Build();
        await using var user = await host.OpenUserAsync();
        var deepest = await SaveAsync(user, "Level 0");
        for (var level = 1; level < levels; level++)
        {
            deepest = await SaveAsync(user, $"Level {level}", ("child", deepest));
        }
        var leaf = await SaveAsync(user, "Leaf");

        // Act
        var error = await Record.ExceptionAsync(() => SaveAsync(user, "Root", ("leaf", leaf), ("deep", deepest)));

        // Assert
        if (saved)
        {
            Assert.Null(error);
            return;
        }
        var rejected = Assert.IsType<PrivateAgentException>(error);
        Assert.Contains("5 levels", rejected.Message);
        Assert.Equal(1, rejected.SubagentIndex);
        Assert.DoesNotContain((await user.Agents.PrivateAgents.LoadAsync(default)).Agents, card => card.Draft.Title == "Root");
    }

    [Fact]
    public async Task AnAgentCanHaveAtMostFiveDirectSubagents()
    {
        // Arrange
        await using var host = new AgentUnitHost { PrivateAgents = new InMemoryPrivateAgentStore() }.Build();
        await using var user = await host.OpenUserAsync();
        var leaf = await SaveAsync(user, "Leaf");
        var children = Enumerable.Range(0, 6).Select(i => ($"child_{i}", leaf)).ToArray();
        await SaveAsync(user, "Five", children[..5]);

        // Act
        var error = await Record.ExceptionAsync(() => SaveAsync(user, "Six", children));

        // Assert
        var rejected = Assert.IsType<PrivateAgentException>(error);
        Assert.Contains("5 direct subagents", rejected.Message);
        Assert.Equal(5, rejected.SubagentIndex);
        Assert.Equal(5, Card(await user.Agents.PrivateAgents.LoadAsync(default), "Five").Draft.Subagents.Count);
    }

    [Fact]
    public async Task ASubagentNameCanBeUsedOnlyOncePerAgent()
    {
        // Arrange
        await using var host = new AgentUnitHost { PrivateAgents = new InMemoryPrivateAgentStore() }.Build();
        await using var user = await host.OpenUserAsync();
        var leaf = await SaveAsync(user, "Leaf");

        // Act
        var error = await Record.ExceptionAsync(() => SaveAsync(user, "Root", ("child", leaf), ("child", leaf)));

        // Assert
        var rejected = Assert.IsType<PrivateAgentException>(error);
        Assert.Contains("already used", rejected.Message);
        Assert.Equal(1, rejected.SubagentIndex);
    }

    [Fact]
    public async Task EachOccurrenceCountsTowardTheSixteenSubagentTreeLimitAndSiblingsKeepTheirOrder()
    {
        // Arrange
        await using var host = new AgentUnitHost { PrivateAgents = new InMemoryPrivateAgentStore() }.Build();
        await using var user = await host.OpenUserAsync();
        var leaf = await SaveAsync(user, "Leaf");
        var branch = await SaveAsync(user, "Branch", [.. Enumerable.Range(0, 4).Select(i => ($"leaf_{i}", leaf))]);
        (string, PrivateAgentDraft)[] siblings = [("third", branch), ("second", branch), ("first", branch), ("leaf", leaf)];
        await SaveAsync(user, "Sixteen", siblings);

        // Act
        var error = await Record.ExceptionAsync(() => SaveAsync(user, "Seventeen", [.. siblings, ("extra", leaf)]));

        // Assert
        var rejected = Assert.IsType<PrivateAgentException>(error);
        Assert.Contains("16 subagents", rejected.Message);
        Assert.Equal(4, rejected.SubagentIndex);
        var card = Card(await user.Agents.PrivateAgents.LoadAsync(default), "Sixteen");
        Assert.Equal(["third", "second", "first", "leaf"], card.Draft.Subagents.Select(child => child.FunctionName));
        Assert.Equal(17, card.ApprovalNodes.Count);
    }

    private static AgentSubagentDraft Pin(string name, PrivateAgentDraft target) =>
        new(name, "Delegate a task.", $"private:{target.Id!.Value:N}", target.Revision!.Value.ToString(CultureInfo.InvariantCulture));

    private static PrivateAgentCard Card(PrivateAgentsPage page, string title) => page.Agents.Single(card => card.Draft.Title == title);

    private static async Task<PrivateAgentDraft> SaveAsync(TayOsTestHost.OpenedUser user, string title,
        params (string Name, PrivateAgentDraft Agent)[] children)
    {
        await user.Agents.PrivateAgents.SaveAsync(new PrivateAgentDraft(null, null, title, "Do a task.", [])
        {
            Subagents = [.. children.Select(child => Pin(child.Name, child.Agent))]
        }, default);
        return Card(await user.Agents.PrivateAgents.LoadAsync(default), title).Draft;
    }
}
