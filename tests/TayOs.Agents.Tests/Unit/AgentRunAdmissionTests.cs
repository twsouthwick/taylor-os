using System.Text.Json.Nodes;
using TayOs.Models;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests.Unit;

/// <summary>
/// Admission reads each queued run request before it checks anything saved. A request it can't read is rejected with an
/// <see cref="ArgumentException"/>. One it reads goes on to the owner's saved private agents, which these tests leave empty, so
/// it's refused as unavailable; PostgreSQL tests admit saved trees and their approvals.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AgentRunAdmissionTests
{
    private const string Accented = "\u00E9";
    private static readonly BuiltInAgentDefinition Typed = new("test.typed", "1", "Typed", "Reads typed sources.", "Read them.",
        [new(TestAgentTools.Mail, true), new(TestAgentTools.Feed, true), new(TestAgentTools.Named, true)]);

    [Fact]
    public async Task AnAdmittedRunKeepsItsExactTypedTargets()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, new AgentAccountResource("selected-account"), feed, new TestAgentTools.NamedResource("a"));
        var test = new AgentUnitHost { BuiltIns = [Typed], Sources = sources };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, ownerId: owner);

        // Act
        var start = await user.Agents.BuiltIn.StartAsync(Typed.Id, Typed.Version, new Dictionary<string, string>
        {
            [TestAgentTools.Mail] = "selected-account",
            [TestAgentTools.Feed] = TestSources.Value(feed),
            [TestAgentTools.Named] = "a"
        }, true, default);

        // Assert
        var requested = JsonNode.Parse(Assert.Single(jobs.Requests).Detail!)!["Definition"]!["Tools"];
        var admitted = JsonNode.Parse(test.Runs.Get(owner, start.RunId!.Value)!.InputJson!)!["Definition"]!["Tools"];
        Assert.True(JsonNode.DeepEquals(requested, admitted));
        Assert.Equal(["account", "feed", "named"], admitted!.AsArray().Select(tool => (string?)tool!["Target"]!["$type"]));
        Assert.Equal((string?)admitted[1]!["Target"]!["FeedId"], feed.FeedId.ToString());
    }

    [Theory]
    [InlineData("unapproved")]
    [InlineData("duplicate tool")]
    public async Task AnUnapprovedOrAmbiguousRequestIsRejectedBeforeAdmission(string change)
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host);
        await user.Agents.BuiltIn.StartAsync(AgentUnitHost.Agent.Id, AgentUnitHost.Agent.Version, new Dictionary<string, string>(), true, default);
        var request = Assert.Single(jobs.Requests);
        var input = JsonNode.Parse(request.Detail!)!.AsObject();
        if (change == "unapproved")
        {
            input["HostedInferenceApproved"] = false;
        }
        else
        {
            input["Definition"]!["Tools"] = new JsonArray(Tool("test.account", Account("a")), Tool("test.account", Account("b")));
        }

        // Act
        var error = await Record.ExceptionAsync(() => jobs.QueueAsync(request with { Id = "edited", Detail = input.ToJsonString() }));

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.Single(jobs.Queued);
    }

    [Fact]
    public async Task TheLargestTreeIsReadWithJsonEscaping()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (_, jobs) = await test.OpenAsync(host);
        var detail = LargestTree();

        // Act
        var error = await Record.ExceptionAsync(() => jobs.QueueAsync(Request(detail)));

        // Assert
        Assert.InRange(detail.Length, 256_001, 256_000 + 16 * 242_000);
        Assert.Equal("agent_definition_unavailable", Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Empty(jobs.Queued);
    }

    [Fact]
    public async Task ATreeRequestPastItsSizeLimitIsRejected()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (_, jobs) = await test.OpenAsync(host);
        var detail = LargestTree() + new string(' ', 256_000);

        // Act
        var error = await Record.ExceptionAsync(() => jobs.QueueAsync(Request(detail)));

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.Empty(jobs.Queued);
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("cycle", false)]
    [InlineData("empty feed", false)]
    [InlineData("built-in with children", false)]
    [InlineData("six children", false)]
    [InlineData("seventeen descendants", false)]
    [InlineData("six levels", false)]
    public async Task NestedKeysChildrenAndToolsAreValidatedWhenARequestIsRead(string tree, bool readable)
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (_, jobs) = await test.OpenAsync(host);
        var leaf = Private([]);
        var valid = Private(Children(Private(Children(leaf, 1)), 1));
        var overDepth = leaf;
        for (var i = 0; i < 6; i++)
        {
            overDepth = Private(Children(overDepth, 1));
        }
        var definition = tree switch
        {
            "valid" => valid,
            "cycle" => With(valid, "Subagents", Children(With(leaf, "Id", (string?)valid["Id"], "Revision", "2"), 1)),
            "empty feed" => Private(Children(With(leaf, "Tools", new JsonArray(Tool("test.feed", Feed(Guid.Empty)))), 1)),
            "built-in with children" => Private(Children(With(valid, "Id", "test.shared", "PrivateTitle", null, "BuiltInTitle", "Built-in",
                "BuiltInFingerprint", new string('A', 64)), 1)),
            "six children" => Private(Children(leaf, 6)),
            "seventeen descendants" => Private(Children(Private(Children(leaf, 4)), 4)),
            _ => overDepth
        };
        var detail = new JsonObject
        {
            ["SnapshotId"] = Guid.NewGuid(), ["Definition"] = definition, ["Trigger"] = 1, ["HostedInferenceApproved"] = true,
            ["Authorization"] = null, ["Schedule"] = null
        }.ToJsonString();

        // Act
        var error = await Record.ExceptionAsync(() => jobs.QueueAsync(Request(detail)));

        // Assert
        if (readable)
        {
            Assert.Equal("agent_definition_unavailable", Assert.IsType<JobFailedException>(error).ErrorCode);
        }
        else
        {
            Assert.IsType<ArgumentException>(error);
        }
        Assert.Empty(jobs.Queued);
    }

    [Fact]
    public async Task ASavedApprovalWithoutNodesCannotRun()
    {
        // Arrange
        var chat = new TayOs.Testing.Fakes.ScriptedChatClient("Must not run.");
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        var start = await user.Agents.BuiltIn.StartAsync(AgentUnitHost.Agent.Id, AgentUnitHost.Agent.Version,
            new Dictionary<string, string>(), true, default);
        jobs.EditInput(start.RunId!.Value, input => input["Authorization"]!.AsObject().Remove("Nodes"));

        // Act
        var outcome = await jobs.RunAsync(start.RunId!.Value);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_run_configuration"), (outcome.Status, outcome.Error));
        Assert.Empty(chat.Runs);
    }

    private static string LargestTree()
    {
        var tools = new JsonArray([.. Enumerable.Range(0, 16).Select(i => Tool($"{Repeat(126)}{i:D2}",
            new JsonObject { ["$type"] = "calendar", ["AccountAlias"] = Repeat(64), ["CalendarId"] = Repeat(512) }))]);
        var leaf = Node(Repeat(128), Repeat(128), Repeat(16_000), tools, []);
        leaf["BuiltInTitle"] = Repeat(160);
        leaf["BuiltInFingerprint"] = new string('A', 64);
        var branch = With(Private(Children(leaf, 4)), "Instructions", Repeat(16_000), "Tools", tools.DeepClone(), "PrivateTitle", Repeat(160));
        var extra = new JsonObject { ["FunctionName"] = "extra", ["Description"] = Repeat(512), ["Definition"] = leaf.DeepClone() };
        var root = With(Private([.. Children(branch, 3), extra]), "Instructions", Repeat(16_000), "Tools", tools.DeepClone(),
            "PrivateTitle", Repeat(160));
        var nodes = new JsonArray();
        Approve(root, "root");
        return new JsonObject
        {
            ["SnapshotId"] = Guid.NewGuid(), ["Definition"] = root, ["Trigger"] = 2, ["HostedInferenceApproved"] = true,
            ["Authorization"] = new JsonObject { ["OwnerId"] = Guid.NewGuid(), ["Nodes"] = nodes }, ["Schedule"] = null
        }.ToJsonString();

        void Approve(JsonNode node, string path)
        {
            nodes.Add(new JsonObject
            {
                ["Path"] = path,
                ["Sources"] = new JsonArray([.. node["Tools"]!.AsArray().Select(tool => new JsonObject
                {
                    ["Selection"] = tool!.DeepClone(),
                    ["Revision"] = new JsonObject { ["Grant"] = Guid.NewGuid(), ["Selection"] = Guid.NewGuid() }
                })])
            });
            foreach (var child in node["Subagents"]!.AsArray())
            {
                Approve(child!["Definition"]!, $"{path}/{child["FunctionName"]}");
            }
        }
    }

    private static string Repeat(int count) => string.Concat(Enumerable.Repeat(Accented, count));

    private static JsonObject Node(string id, string revision, string instructions, JsonArray tools, JsonNode[] subagents) => new()
    {
        ["Id"] = id, ["Revision"] = revision, ["Instructions"] = instructions, ["Tools"] = tools, ["BuiltInTitle"] = null,
        ["BuiltInFingerprint"] = null, ["PrivateTitle"] = null, ["Subagents"] = new JsonArray(subagents)
    };

    private static JsonObject Private(JsonNode[] children)
    {
        var node = Node($"private:{Guid.NewGuid():N}", "1", "Run the task.", [], children);
        node["PrivateTitle"] = "Private";
        return node;
    }

    private static JsonNode[] Children(JsonObject target, int count) =>
        [.. Enumerable.Range(0, count).Select(i => (JsonNode)new JsonObject
        {
            ["FunctionName"] = $"child_{i}", ["Description"] = Repeat(512), ["Definition"] = target.DeepClone()
        })];

    private static JsonObject With(JsonObject node, params object?[] changes)
    {
        var changed = node.DeepClone().AsObject();
        for (var i = 0; i < changes.Length; i += 2)
        {
            changed[(string)changes[i]!] = changes[i + 1] switch
            {
                JsonNode value => value.DeepClone(),
                JsonNode[] values => new JsonArray([.. values.Select(value => value.DeepClone())]),
                string text => text,
                _ => null
            };
        }
        return changed;
    }

    private static JsonObject Tool(string id, JsonObject target) => new() { ["Id"] = id, ["Target"] = target };

    private static JsonObject Account(string alias) => new() { ["$type"] = "account", ["Alias"] = alias };

    private static JsonObject Feed(Guid id) => new() { ["$type"] = "feed", ["FeedId"] = id };

    private static TabWorkRequest Request(string detail) =>
        new($"request-{Guid.NewGuid():N}", "agents", "Run agent", Detail: detail, Kind: AgentJobKinds.Run);
}
