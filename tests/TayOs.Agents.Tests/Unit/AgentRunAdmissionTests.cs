using System.Text.Json;
using TayOs.Models;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AgentRunAdmissionTests
{
    [Fact]
    public void AdmissionPreservesExactTypedTargets()
    {
        AgentRunToolSelection[] targets =
        [
            new("test.account", new AgentAccountTarget("selected-account")),
            new("test.calendar", new AgentCalendarTarget("selected-account", "selected-calendar")),
            new("test.feed", new AgentFeedTarget(Guid.NewGuid()))
        ];
        var input = new AgentRunInput(Guid.NewGuid(), new("test.agent", "v1", "Run the task.", targets),
            AgentRunTrigger.Cron, true);

        var admitted = AgentRunAdmission.Read(Request(input));

        Assert.Equal(input.SnapshotId, admitted.SnapshotId);
        Assert.Equal(targets, admitted.Definition.Tools);
    }

    [Fact]
    public void AdmissionRejectsMissingApprovalAndAmbiguousToolSelection()
    {
        var input = new AgentRunInput(Guid.NewGuid(), new("test.agent", "v1", "Run the task.", []),
            AgentRunTrigger.Manual, false);
        Assert.Throws<ArgumentException>(() => AgentRunAdmission.Read(Request(input)));

        var duplicate = input with
        {
            HostedInferenceApproved = true,
            Definition = input.Definition with
            {
                Tools = [new("test.account", new AgentAccountTarget("a")), new("test.account", new AgentAccountTarget("b"))]
            }
        };
        Assert.Throws<ArgumentException>(() => AgentRunAdmission.Read(Request(duplicate)));
    }

    [Fact]
    public void AdmissionReadsMaximumTreeWithJsonEscapingAndRejectsOversizedInput()
    {
        var idPrefix = new string('\u00E9', 126);
        var tools = Enumerable.Range(0, 16).Select(i => new AgentRunToolSelection($"{idPrefix}{i:D2}",
            new AgentCalendarTarget(new('\u00E9', 64), new('\u00E9', 512)))).ToArray();
        var leaf = new AgentDefinitionSnapshot(new('\u00E9', 128), new('\u00E9', 128), new('\u00E9', 16_000), tools)
        {
            BuiltInTitle = new('\u00E9', 160),
            BuiltInFingerprint = new('A', 64)
        };
        var branch = Private(Children(leaf, 4)) with { Instructions = leaf.Instructions, Tools = tools, PrivateTitle = leaf.BuiltInTitle };
        var root = Private([.. Children(branch, 3), new("extra", new('\u00E9', 512), leaf)]) with
        {
            Instructions = leaf.Instructions,
            Tools = tools,
            PrivateTitle = leaf.BuiltInTitle
        };
        var owner = Guid.NewGuid();
        var approval = new AgentRunAuthorization(owner, [.. root.Nodes().Select(node =>
            new AgentNodeApproval(node.Path, [.. node.Definition.Tools.Select(tool => new AgentSourceApproval(tool, new(Guid.NewGuid(), Guid.NewGuid())))]))]);
        var request = Request(new(Guid.NewGuid(), root, AgentRunTrigger.Cron, true, approval));

        var admitted = AgentRunAdmission.Read(request);
        Assert.True(root.MatchesTree(admitted.Definition));
        Assert.Equal(16, admitted.Definition.Descendants().Count());
        Assert.True(admitted.Authorization?.Matches(admitted.Definition));
        Assert.Throws<ArgumentException>(() => AgentRunAdmission.Read(request with { Detail = request.Detail + new string(' ', 256_000) }));
    }

    [Fact]
    public void AdmissionValidatesNestedKeysChildrenAndTools()
    {
        var leaf = Private([]);
        var valid = Private(Children(Private(Children(leaf, 1)), 1));
        var input = new AgentRunInput(Guid.NewGuid(), valid, AgentRunTrigger.Manual, true);
        Assert.True(input.IsValid);

        var cycle = valid with { Subagents = Children(leaf with { Id = valid.Id, Revision = "2" }, 1) };
        var invalidTarget = leaf with { Tools = [new("test.feed", new AgentFeedTarget(Guid.Empty))] };
        var builtInWithChildren = valid with
        {
            Id = "test.shared", PrivateTitle = null, BuiltInTitle = "Built-in", BuiltInFingerprint = new('A', 64)
        };
        var overDepth = leaf;
        for (var i = 0; i < 6; i++)
        {
            overDepth = Private(Children(overDepth, 1));
        }

        foreach (var invalid in new[] { cycle, Private(Children(invalidTarget, 1)), Private(Children(builtInWithChildren, 1)),
            Private(Children(leaf, 6)), Private(Children(Private(Children(leaf, 4)), 4)), overDepth })
        {
            Assert.False((input with { Definition = invalid }).IsValid);
        }
    }

    [Fact]
    public void AdmissionReadsSnapshotsSavedBeforeSubagents()
    {
        const string legacy = """
            {"SnapshotId":"1371ff1c-bb64-4522-bc0f-62162eb95446","Definition":{
              "Id":"private:d1d2bf4c8297484eacf70427227dfcc7","Revision":"1","Instructions":"Legacy.",
              "Tools":[],"PrivateTitle":"Saved"},"Trigger":1,"HostedInferenceApproved":true,
              "Authorization":{"OwnerId":"fe522749-e945-466d-921b-de957c5bb685","Sources":[]}}
            """;
        var input = AgentRunStore.ReadInput(legacy);
        Assert.NotNull(input);
        Assert.Empty(input.Definition.Subagents);
        var approval = Assert.IsType<AgentRunAuthorization>(input.Authorization);
        var nodes = approval.MatchingNodes(input.Definition);
        Assert.NotNull(nodes);
        Assert.Equal("root", Assert.Single(nodes).Path);
        Assert.False(approval.Matches(input.Definition with { Subagents = Children(Private([]), 1) }));
    }

    private static AgentDefinitionSnapshot Private(AgentSubagentSnapshot[] children) =>
        new($"private:{Guid.NewGuid():N}", "1", "Run the task.", []) { PrivateTitle = "Private", Subagents = children };

    private static AgentSubagentSnapshot[] Children(AgentDefinitionSnapshot target, int count) =>
        [.. Enumerable.Range(0, count).Select(i => new AgentSubagentSnapshot($"child_{i}", new('\u00E9', 512), target))];

    private static TabWorkRequest Request(AgentRunInput input) =>
        new("request", "agents", "Run agent", Detail: JsonSerializer.Serialize(input));
}
