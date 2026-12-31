using System.Text.Json;
using System.Text.Json.Nodes;
using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;
using Xunit;
using static TayOs.Tests.Unit.PrivateAgentRuns;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentReadToolTests
{
    private const string ImageTool = "test.named-image";
    private const string ImageInstructions = "Some tool results include an image.";

    [Theory]
    [InlineData("built-in", TestAgentTools.Feed)]
    [InlineData("private", TestAgentTools.Mail)]
    [InlineData("private", TestAgentTools.Named)]
    public async Task RegisteredPluginUsesOnlyTheExactRunBinding(string agent, string toolId)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var (resource, other) = Resources(toolId);
        var sources = new TestSources(owner, resource, other) { Excerpt = "Untrusted synthetic excerpt." };
        var builtIn = ToolAgent(toolId);
        var test = new AgentUnitHost { Sources = sources, BuiltIns = [AgentUnitHost.Agent, builtIn] };
        var offered = new List<string>();
        var instructions = new List<string?>();
        var results = new List<object?>();
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            instructions.Add(options!.Instructions);
            offered.AddRange(options.Tools!.Select(tool => tool.Name));
            results.Add(await options.Tools!.OfType<AIFunction>().First().InvokeAsync(new() { ["limit"] = 2 }, ct));
            return FakeChatClient.Reply("Synthetic result.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = agent == "built-in"
            ? await StartBuiltInAsync(user, builtIn, (toolId, resource))
            : await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(toolId, resource)]));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal(WorkItemStatus.Completed, outcome.Status);
        Assert.Equal([toolId.Replace('.', '_')], offered);
        Assert.Contains("untrusted", Assert.Single(instructions), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Untrusted synthetic excerpt.", Excerpt(Assert.Single(results)));
        Assert.Equal([(owner, resource)], sources.Reads);
    }

    [Fact]
    public async Task AListedSourceTheOwnerCantChooseCannotBeSaved()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var available = new TestAgentTools.NamedResource("a");
        var disabled = new TestAgentTools.NamedResource("b");
        var sources = new TestSources(owner, available, disabled) { Disabled = { "b" } };
        var test = new AgentUnitHost { Sources = sources, ListPluginSources = true };
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host, ownerId: owner);

        // Act
        var error = await Record.ExceptionAsync(() => SaveAsync(user, "Agent", [Tool(TestAgentTools.Named, disabled)]));

        // Assert
        Assert.IsType<PrivateAgentException>(error);
        Assert.Empty((await user.Agents.PrivateAgents.LoadAsync(default)).Agents);
    }

    [Theory]
    [InlineData(ModelUse.Never, false)]
    [InlineData(ModelUse.OnlyWhenSelected, true)]
    public async Task AModuleScopeCanOnlyApproveAnAccountWhoseDataMayReachTheModel(ModelUse model, bool approved)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var selected = new AgentAccountResource("a");
        var sources = new TestSources(owner, selected) { DataUse = { ["a"] = new AccountDataUse(model) } };
        var test = new AgentUnitHost { Sources = sources, BuiltIns = [ToolAgent(TestAgentTools.Mail)] };
        var chat = new ScriptedChatClient("Synthetic result.");
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);

        // Act
        var start = await user.Agents.BuiltIn.StartAsync("plugin.built-in", "1",
            new Dictionary<string, string> { [TestAgentTools.Mail] = TestSources.Value(selected) }, true, default);

        // Assert
        Assert.Equal(approved, start.RunId is not null);
        Assert.Equal(approved, start.Error is null);
        Assert.Equal(approved, jobs.Queued.Any());
        Assert.Empty(chat.Runs);
    }

    [Fact]
    public async Task AListedSourceIsRecheckedBeforeARunReadsIt()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var selected = new TestAgentTools.NamedResource("a");
        var sources = new TestSources(owner, selected);
        var test = new AgentUnitHost { Sources = sources, ListPluginSources = true };
        var chat = new ScriptedChatClient("Synthetic result.");
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(TestAgentTools.Named, selected)]));
        sources.Revision = Guid.NewGuid();

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_target_access"), (outcome.Status, outcome.Error));
        Assert.Empty(sources.Reads);
        Assert.Empty(chat.Runs);
    }

    [Fact]
    public async Task EachNodeOfATreeSeesOnlyItsOwnToolsAndItsReadsAreAttributedToIt()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var first = new AgentFeedResource(Guid.NewGuid());
        var second = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, first, second);
        var test = new AgentUnitHost { Sources = sources };
        var turns = new List<(string Node, string[] Tools)>();
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            var node = new[] { "Root", "Child", "Nested", "Sibling" }.Single(title => IsNode(options, title));
            var functions = options!.Tools!.OfType<AIFunction>().ToArray();
            turns.Add((node, [.. functions.Select(function => function.Name)]));
            foreach (var function in functions)
            {
                await (function.Name == "test_feed" ? function.InvokeAsync(new(), ct) : DelegateAsync(function, ct));
            }
            return FakeChatClient.Reply(node == "Root" ? "Root result." : DelegatedOutput);
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var nested = await SaveAsync(user, "Nested", [Tool(TestAgentTools.Feed, first)]);
        var child = await SaveAsync(user, "Child", [Tool(TestAgentTools.Feed, second)], ("nested", nested));
        var sibling = await SaveAsync(user, "Sibling", []);
        var root = await SaveAsync(user, "Root", [Tool(TestAgentTools.Feed, first)], ("child", child), ("sibling", sibling));
        var run = await StartAsync(test, host, user, jobs, root);

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal(WorkItemStatus.Completed, outcome.Status);
        Assert.Equal([("Root", "test_feed,child,sibling"), ("Child", "test_feed,nested"), ("Nested", "test_feed"), ("Sibling", "")],
            turns.Select(turn => (turn.Node, string.Join(',', turn.Tools))));
        Assert.Equal([(owner, (AgentToolResource)first), (owner, second), (owner, first)], sources.Reads);
        var tree = (await user.Agents.History.ReadAsync(run, default))!.Tree!;
        Assert.Equal([$"Feed: {first.FeedId}"], Single(tree).Sources.Select(source => source.Label));
        Assert.Equal([$"Feed: {second.FeedId}"], Single(tree.Children[0]).Sources.Select(source => source.Label));
        Assert.Equal([$"Feed: {first.FeedId}"], Single(tree.Children[0].Children[0]).Sources.Select(source => source.Label));
        Assert.Empty(Single(tree.Children[1]).Sources);
    }

    [Fact]
    public async Task ARootNodeCannotReadThroughAToolBoundToItsChild()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed);
        var test = new AgentUnitHost { Sources = sources };
        string[]? childTools = null;
        FunctionResultContent? rootFeedCall = null;
        var model = new FakeChatClient((messages, options) =>
        {
            if (IsNode(options, "Child"))
            {
                childTools = [.. options!.Tools!.Select(tool => tool.Name)];
                return Task.FromResult(FakeChatClient.Reply(DelegatedOutput));
            }
            var results = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>().ToArray();
            if (results.Length == 0)
            {
                return Task.FromResult(Call("call-child", "child", new() { ["task"] = DelegatedTask }));
            }
            if (results.Length == 1)
            {
                // A model can name any function, including one bound only to its child.
                return Task.FromResult(Call("call-feed", "test_feed", new() { ["limit"] = 1 }));
            }
            rootFeedCall = results.Single(result => result.CallId == "call-feed");
            return Task.FromResult(FakeChatClient.Reply("Root result."));
        });
        // Function calls are dispatched by name against the turn's own tools, as the user's Copilot chat client does.
        using var chat = new FunctionInvokingChatClient(model);
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var child = await SaveAsync(user, "Child", [Tool(TestAgentTools.Feed, feed)]);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [], ("child", child)));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        // The root's turn carries only its own tools, so function invocation rejects the child's tool name before any
        // binding is reached, and the run continues safely without a read.
        Assert.Contains("test_feed", childTools!);
        Assert.Contains("not found", Assert.IsType<string>(rootFeedCall!.Result), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(sources.Reads);
        Assert.Equal(WorkItemStatus.Completed, outcome.Status);
        var detail = (await user.Agents.History.ReadAsync(run, default))!;
        Assert.Equal("Root result.", detail.Result!.Text);
        Assert.Empty(Single(detail.Tree!).Sources);
        Assert.Empty(Single(detail.Tree!.Children[0]).Sources);

        static ChatResponse Call(string id, string name, Dictionary<string, object?> arguments) =>
            new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id, name, arguments)]));
    }

    [Fact]
    public async Task ChangingOnlyAChildGrantRejectsTheTreeAndStopsThatNodesReads()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var rootFeed = new AgentFeedResource(Guid.NewGuid());
        var childFeed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, rootFeed, childFeed) { Excerpt = "Must not be disclosed." };
        sources.DuringRead = _ =>
        {
            sources.Revisions[childFeed] = Guid.NewGuid();
            return Task.CompletedTask;
        };
        var test = new AgentUnitHost { Sources = sources };
        Exception? childRead = null;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (IsNode(options, "Child"))
            {
                childRead = await Record.ExceptionAsync(async () => await Function(options, "test_feed").InvokeAsync(new(), ct));
                return FakeChatClient.Reply(DelegatedOutput);
            }
            await DelegateAsync(Function(options, "child"), ct);
            return FakeChatClient.Reply("Root result.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var child = await SaveAsync(user, "Child", [Tool(TestAgentTools.Feed, childFeed)]);
        var root = await SaveAsync(user, "Root", [Tool(TestAgentTools.Feed, rootFeed)], ("child", child));
        var run = await StartAsync(test, host, user, jobs, root);

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        var denied = Assert.IsType<JobFailedException>(childRead);
        Assert.Equal("agent_target_access", denied.ErrorCode);
        Assert.DoesNotContain("Must not be disclosed.", denied.Message);
        Assert.Equal((WorkItemStatus.Failed, "agent_subagent_access"), (outcome.Status, outcome.Error));
        Assert.Contains("root/child", outcome.Message);
        Assert.Equal([(owner, (AgentToolResource)childFeed)], sources.Reads);
        Assert.Null((await user.Agents.History.ReadAsync(run, default))!.Result);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("reordered")]
    [InlineData("changed")]
    [InlineData("duplicated")]
    public async Task ARunWhoseSavedNodeApprovalsWereChangedIsNotAuthorized(string change)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var first = new AgentFeedResource(Guid.NewGuid());
        var second = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, first, second);
        var test = new AgentUnitHost { Sources = sources };
        var chat = new ScriptedChatClient();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var nested = await SaveAsync(user, "Nested", [Tool(TestAgentTools.Feed, first)]);
        var child = await SaveAsync(user, "Child", [Tool(TestAgentTools.Feed, second)], ("nested", nested));
        var sibling = await SaveAsync(user, "Sibling", []);
        var root = await SaveAsync(user, "Root", [Tool(TestAgentTools.Feed, first)], ("child", child), ("sibling", sibling));
        var run = await StartAsync(test, host, user, jobs, root);
        var resolved = sources.Resolutions.Count;
        jobs.EditInput(run, input => EditApprovals(input, change));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_run_not_authorized"), (outcome.Status, outcome.Error));
        Assert.Equal(resolved, sources.Resolutions.Count);
        Assert.Empty(sources.Reads);
        Assert.Empty(chat.Runs);
        var detail = (await user.Agents.History.ReadAsync(run, default))!;
        Assert.Null(detail.Result);
        Assert.All(Nodes(detail.Tree!).SelectMany(node => node.Calls), call =>
        {
            Assert.Equal(AgentRunCallStatus.Failed, call.Status);
            Assert.Null(call.SourceCount);
            Assert.Null(call.ToolCalls);
            Assert.Empty(call.Sources);
        });
    }

    [Fact]
    public async Task SourceChoicesUseTheOpenedUsersScope()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var source = new TestAgentTools.NamedResource("a");
        var test = new AgentUnitHost { Sources = new TestSources(owner, source), ListPluginSources = true };
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host, ownerId: owner);
        var (another, _) = await test.OpenAsync(host);

        // Act
        var error = await Record.ExceptionAsync(() => SaveAsync(another, "Agent", [Tool(TestAgentTools.Named, source)]));

        // Assert
        Assert.IsType<PrivateAgentException>(error);
        Assert.Equal(["a"], Choice(await user.Agents.PrivateAgents.LoadAsync(default)).Options.Select(option => option.Value));
        Assert.Empty(Choice(await another.Agents.PrivateAgents.LoadAsync(default)).Options);

        static PrivateAgentToolChoice Choice(PrivateAgentsPage page) => page.Tools.Single(tool => tool.Id == TestAgentTools.Named);
    }

    [Theory]
    [InlineData(TestAgentTools.Feed, "feedId")]
    [InlineData(TestAgentTools.Mail, "alias")]
    [InlineData(TestAgentTools.Mail, "ownerId")]
    public async Task ModelCannotSupplyScopeEvenWhenOtherResourcesBelongToTheSameOwner(string toolId, string argument)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var (resource, other) = Resources(toolId);
        var sources = new TestSources(owner, resource, other);
        var test = new AgentUnitHost { Sources = sources };
        Exception? read = null;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            read = await Record.ExceptionAsync(async () =>
                await Function(options, toolId.Replace('.', '_')).InvokeAsync(new() { [argument] = TestSources.Value(other) }, ct));
            return FakeChatClient.Reply("The model tried to continue.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(toolId, resource)]));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal("agent_tool_contract", Assert.IsType<JobFailedException>(read).ErrorCode);
        Assert.Equal((WorkItemStatus.Failed, "agent_tool_contract"), (outcome.Status, outcome.Error));
        Assert.Empty(sources.Reads);
    }

    [Theory]
    [InlineData("grant", "agent_target_access")]
    [InlineData("oversized", "agent_tool_limit")]
    public async Task DeniesDisclosureEvenIfTheModelSwallowsTheToolFailure(string scenario, string errorCode)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var secret = "Never return this.";
        var sources = new TestSources(owner, feed) { Excerpt = scenario == "oversized" ? secret + new string('a', 16 * 1024) : secret };
        sources.DuringRead = _ =>
        {
            sources.Revision = scenario == "grant" ? null : sources.Revision;
            return Task.CompletedTask;
        };
        var test = new AgentUnitHost { Sources = sources };
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            await Record.ExceptionAsync(async () => await Function(options, "test_feed").InvokeAsync(new(), ct));
            return FakeChatClient.Reply("The model tried to continue.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(TestAgentTools.Feed, feed)]));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, errorCode), (outcome.Status, outcome.Error));
        Assert.Single(sources.Reads);
        Assert.DoesNotContain(secret, outcome.Message);
        Assert.Null((await user.Agents.History.ReadAsync(run, default))!.Result);
    }

    [Fact]
    public async Task ADatabaseFailureDuringAReadIsRetriedWithoutDisclosure()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed) { DuringRead = _ => throw new TimeoutException("Never return this.") };
        var test = new AgentUnitHost { Sources = sources, IsTransient = exception => exception is TimeoutException };
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            await Record.ExceptionAsync(async () => await Function(options, "test_feed").InvokeAsync(new(), ct));
            return FakeChatClient.Reply("The model tried to continue.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(TestAgentTools.Feed, feed)]));

        // Act
        var error = await Record.ExceptionAsync(() => jobs.RunAsync(run));

        // Assert
        var transient = Assert.IsType<TransientJobException>(error);
        Assert.Equal("agent_run_database", transient.ErrorCode);
        Assert.DoesNotContain("Never return this.", transient.Message);
        Assert.Single(sources.Reads);
    }

    [Fact]
    public void RegisteringTheSameAgentToolsTwiceFails()
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.TayOs.AddTestAgentTools();

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => builder.TayOs.AddTestAgentTools());
    }

    [Fact]
    public async Task AnAgentCannotBeSavedWithAnUnregisteredTool()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var test = new AgentUnitHost { Sources = new TestSources(owner, feed) };
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host, ownerId: owner);

        // Act
        var error = await Record.ExceptionAsync(() => SaveAsync(user, "Agent", [Tool("unregistered.tool", feed)]));

        // Assert
        Assert.IsType<PrivateAgentException>(error);
        Assert.Empty((await user.Agents.PrivateAgents.LoadAsync(default)).Agents);
    }

    [Theory]
    [InlineData(BuiltInAgentMode.ToolCalls)]
    [InlineData(BuiltInAgentMode.PreRead)]
    public async Task AnotherOwnersAuthorizationCannotDispatchARead(BuiltInAgentMode mode)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed);
        var agent = ToolAgent(TestAgentTools.Feed) with { Mode = mode };
        var test = new AgentUnitHost { Sources = sources, BuiltIns = [AgentUnitHost.Agent, agent] };
        var chat = new ScriptedChatClient();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartBuiltInAsync(user, agent, (TestAgentTools.Feed, feed));
        jobs.EditInput(run, input => input["Authorization"]!["OwnerId"] = Guid.NewGuid());

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_target_access"), (outcome.Status, outcome.Error));
        Assert.Empty(sources.Reads);
        Assert.Empty(chat.Runs);
    }

    [Fact]
    public async Task AScheduledRunWithoutItsSavedApprovalIsNotAuthorized()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed);
        var test = new AgentUnitHost { Sources = sources };
        var chat = new ScriptedChatClient();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(TestAgentTools.Feed, feed)]));
        jobs.EditInput(run, input => input.Remove("Authorization"));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_run_not_authorized"), (outcome.Status, outcome.Error));
        Assert.Empty(sources.Reads);
        Assert.Empty(chat.Runs);
    }

    [Fact]
    public async Task AgentRunsWithAnyChatClientAndPassesOnlyTheRunsToolsAndRecheck()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed) { Excerpt = "Untrusted synthetic excerpt." };
        var test = new AgentUnitHost { Sources = sources };
        ChatOptions? sent = null;
        object? read = null;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            sent = options;
            await ((Func<CancellationToken, Task>)options!.AdditionalProperties![AiChatOptions.BeforeDispatch]!)(ct);
            read = await Function(options, "test_feed").InvokeAsync(new() { ["limit"] = 2 }, ct);
            return FakeChatClient.Reply("Synthetic result.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(TestAgentTools.Feed, feed)]));

        // Act
        await jobs.RunAsync(run);

        // Assert
        Assert.Contains("untrusted", sent!.Instructions, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(true, sent.AdditionalProperties![AiChatOptions.DiscardSessionFiles]);
        Assert.Equal(["test_feed"], sent.Tools!.Select(tool => tool.Name));
        Assert.Equal("Untrusted synthetic excerpt.", Excerpt(read));
        Assert.Equal("Synthetic result.", (await user.Agents.History.ReadAsync(run, default))!.Result!.Text);
        Assert.Equal([(owner, (AgentToolResource)feed)], sources.Reads);
    }

    [Fact]
    public async Task APreReadAgentNeedsItsMinimumSources()
    {
        // Arrange
        var test = new AgentUnitHost { Sources = new TestSources(Guid.NewGuid()), BuiltIns = [AgentUnitHost.Agent, PreRead] };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host);

        // Act
        var start = await user.Agents.BuiltIn.StartAsync(PreRead.Id, PreRead.Version, new Dictionary<string, string>(), true, default);

        // Assert
        Assert.Equal((null, "Choose at least one source for Plugin digest."), (start.RunId, start.Error));
        Assert.Empty(jobs.Queued);
    }

    [Fact]
    public async Task APreReadAgentReadsBriefingsUpFrontAndGivesTheModelNoTools()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed) { Excerpt = "Untrusted synthetic excerpt." };
        var test = new AgentUnitHost { Sources = sources, BuiltIns = [AgentUnitHost.Agent, PreRead] };
        var chat = new ScriptedChatClient("Synthetic digest.");
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartBuiltInAsync(user, PreRead, (TestAgentTools.Feed, feed));

        // Act
        await jobs.RunAsync(run);

        // Assert
        var (messages, options) = Assert.Single(chat.Runs);
        Assert.Null(options!.Tools);
        var prompt = Assert.Single(messages).Text;
        Assert.Contains("""[{"Label":"test.feed","UntrustedSourceItems":[{"Title":"Synthetic feed item","Timestamp":null,"Excerpt":"Untrusted synthetic excerpt."}]}]""", prompt);
        Assert.DoesNotContain("https://", prompt);
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal("Synthetic digest.", result.Text);
        Assert.Equal(["test.feed: 1 record(s) consulted.", "Absent: Unavailable to this run (no source selected)."], result.SourceStatuses);
        var source = Assert.Single(result.Sources);
        Assert.Equal(("test.feed: Synthetic feed item", "https://feed.example.test/item"), (source.Label, source.Url));
        Assert.Equal([(owner, (AgentToolResource)feed)], sources.Reads);
    }

    [Fact]
    public async Task APreReadAgentWithoutRecordsDoesNotCallTheModel()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var test = new AgentUnitHost { Sources = new TestSources(owner, feed) { Excerpt = "" }, BuiltIns = [AgentUnitHost.Agent, PreRead] };
        var chat = new ScriptedChatClient();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var run = await StartBuiltInAsync(user, PreRead, (TestAgentTools.Feed, feed));

        // Act
        await jobs.RunAsync(run);

        // Assert
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal("No records were available to summarize.", result.Text);
        Assert.Equal(["test.feed: Available, but no matching records.", "Absent: Unavailable to this run (no source selected)."],
            result.SourceStatuses);
        Assert.Empty(chat.Runs);
    }

    [Fact]
    public async Task APreReadAgentNeedsABriefingReaderForEachOfItsTools()
    {
        // Arrange
        var unreadable = PreRead with { Tools = [new(TestAgentTools.Mail, Required: true)] };
        var test = new AgentUnitHost { Sources = new TestSources(Guid.NewGuid()), BuiltIns = [AgentUnitHost.Agent, unreadable] };

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            await using var host = test.Build();
            var (user, _) = await test.OpenAsync(host);
            await user.Agents.BuiltIn.LoadAsync(default);
        });

        // Assert
        Assert.Contains("no briefing reader", Assert.IsType<InvalidOperationException>(error).Message);
    }

    [Fact]
    public async Task AnImageToolSendsNoImageWithoutTheAgentsOptIn()
    {
        // Arrange
        var (test, sources, images) = ImageHost();
        var results = new List<object?>();
        var instructions = new List<string?>();
        var chat = ImageChat(results, instructions);
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, sources.Owner);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Agent", [Tool(ImageTool, TestImages.Source)]));

        // Act
        await jobs.RunAsync(run);

        // Assert
        Assert.Equal("Untrusted synthetic excerpt.", Excerpt(Assert.Single(results)));
        Assert.Equal(0, images.ImageReads);
        Assert.DoesNotContain(ImageInstructions, Assert.Single(instructions));
        Assert.DoesNotContain((await user.Agents.History.ReadAsync(run, default))!.Result!.Sources,
            source => source.Label == TestImages.Citation);
    }

    [Fact]
    public async Task AnImageToolSendsItsImageWithTheAgentsOptInAndCitesIt()
    {
        // Arrange
        var (test, sources, images) = ImageHost();
        var results = new List<object?>();
        var instructions = new List<string?>();
        var chat = ImageChat(results, instructions);
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, sources.Owner);
        var agent = await SaveAsync(user, "Agent", [Tool(ImageTool, TestImages.Source, allowImages: true)]);
        var run = await StartAsync(test, host, user, jobs, agent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        var contents = Assert.IsType<AIContent[]>(Assert.Single(results));
        Assert.Equal("""{"excerpt":"Untrusted synthetic excerpt."}""", Assert.IsType<TextContent>(contents[0]).Text);
        Assert.Contains(TestImages.Citation, Assert.IsType<TextContent>(contents[1]).Text);
        var image = Assert.IsType<DataContent>(contents[2]);
        Assert.Equal("image/jpeg", image.MediaType);
        Assert.Equal(TestImages.Jpeg, image.Data.ToArray());
        Assert.Equal(1, images.ImageReads);
        Assert.Contains(ImageInstructions, Assert.Single(instructions));
        Assert.Contains(new SourceAttribution(TestImages.Citation, "https://camera.example.test/"),
            (await user.Agents.History.ReadAsync(run, default))!.Result!.Sources);
    }

    [Theory]
    [InlineData("too-large", "agent_tool_contract")]
    [InlineData("wrong-type", "agent_tool_contract")]
    [InlineData("gif", "agent_tool_contract")]
    [InlineData("budget", "agent_tool_limit")]
    [InlineData("revoked", "agent_target_access")]
    public async Task ImagesOutsideTheLimitsOrAfterAccessChangesAreNeverSent(string scenario, string errorCode)
    {
        // Arrange
        var (test, sources, images) = ImageHost();
        images.Next = scenario switch
        {
            "too-large" => () => TestImages.Image([.. TestImages.Jpeg, .. new byte[AgentToolImage.MaxBytes]]),
            "wrong-type" => () => TestImages.Image(TestImages.Jpeg, "image/png"),
            "gif" => () => TestImages.Image([.. "GIF89a"u8, 0, 0], "image/gif"),
            "revoked" => () =>
            {
                sources.Revision = Guid.NewGuid();
                return TestImages.Image(TestImages.Jpeg);
            },
            _ => images.Next
        };
        var sent = new List<object?>();
        Exception? rejected = null;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            var tool = Function(options, "test_named-image");
            for (var call = 0; call < (scenario == "budget" ? 4 : 0); call++)
            {
                sent.Add(await tool.InvokeAsync(new(), ct));
            }
            rejected = await Record.ExceptionAsync(async () => await tool.InvokeAsync(new(), ct));
            return FakeChatClient.Reply("The model tried to continue.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, sources.Owner);
        var agent = await SaveAsync(user, "Agent", [Tool(ImageTool, TestImages.Source, allowImages: true)]);
        var run = await StartAsync(test, host, user, jobs, agent);

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, errorCode), (outcome.Status, outcome.Error));
        Assert.IsAssignableFrom<JobFailureException>(rejected);
        Assert.All(sent, result => Assert.IsType<AIContent[]>(result));
        Assert.Equal(scenario == "budget" ? 4 : 0, sent.Count);
    }

    [Fact]
    public async Task AToolWithoutImagesCannotBeSavedWithImagesAllowed()
    {
        // Arrange
        var (test, sources, _) = ImageHost();
        await using var host = test.Build();
        var (user, _) = await test.OpenAsync(host, ownerId: sources.Owner);

        // Act
        var error = await Record.ExceptionAsync(() =>
            SaveAsync(user, "Agent", [Tool(TestAgentTools.Named, TestImages.Source, allowImages: true)]));

        // Assert
        Assert.IsType<PrivateAgentException>(error);
        Assert.Empty((await user.Agents.PrivateAgents.LoadAsync(default)).Agents);
    }

    private static readonly BuiltInAgentDefinition PreRead = new("plugin.pre-read", "1", "Plugin digest",
        "Digest selected plugin sources.", "Summarize the selected sources.",
        [new(TestAgentTools.Feed, Required: false), new("plugin.absent", Required: false) { UnavailableLabel = "Absent" }])
    {
        Mode = BuiltInAgentMode.PreRead,
        MinimumSources = 1
    };

    private static BuiltInAgentDefinition ToolAgent(string toolId) => new("plugin.built-in", "1", "Plugin agent",
        "Reads a plugin source.", "Summarize the selected source.", [new(toolId, Required: true)]);

    private static (AgentToolResource Selected, AgentToolResource Other) Resources(string toolId) => toolId switch
    {
        TestAgentTools.Feed => (new AgentFeedResource(Guid.NewGuid()), new AgentFeedResource(Guid.NewGuid())),
        TestAgentTools.Mail => (new AgentAccountResource("a"), new AgentAccountResource("b")),
        _ => (new TestAgentTools.NamedResource("a"), new TestAgentTools.NamedResource("b"))
    };

    private static async Task<Guid> StartBuiltInAsync(TayOsTestHost.OpenedUser user, BuiltInAgentDefinition agent,
        params (string Tool, AgentToolResource Resource)[] selections)
    {
        var start = await user.Agents.BuiltIn.StartAsync(agent.Id, agent.Version,
            selections.ToDictionary(selection => selection.Tool, selection => TestSources.Value(selection.Resource)), true, default);
        return start.RunId ?? throw new InvalidOperationException(start.Error);
    }

    private static string? Excerpt(object? result) =>
        Assert.IsType<JsonElement>(result).GetProperty("excerpt").GetString();

    private static AgentRunCall Single(AgentRunNode node) => Assert.Single(node.Calls);

    private static IEnumerable<AgentRunNode> Nodes(AgentRunNode node) => [node, .. node.Children.SelectMany(Nodes)];

    private static void EditApprovals(JsonObject input, string change)
    {
        var nodes = input["Authorization"]!["Nodes"]!.AsArray();
        JsonNode Node(int index) => nodes[index]!.DeepClone();
        JsonNode Changed()
        {
            var node = Node(1).AsObject();
            node["Sources"] = nodes[0]!["Sources"]!.DeepClone();
            return node;
        }
        JsonNode[] edited = change switch
        {
            "missing" => [Node(0), Node(1), Node(2)],
            "extra" => [Node(0), Node(1), Node(2), Node(3), new JsonObject { ["Path"] = "root/extra", ["Sources"] = new JsonArray() }],
            "reordered" => [Node(0), Node(2), Node(1), Node(3)],
            "changed" => [Node(0), Changed(), Node(2), Node(3)],
            "duplicated" => [Node(0), Node(1), Node(2), Node(2)],
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        input["Authorization"]!["Nodes"] = new JsonArray(edited);
    }

    private static (AgentUnitHost Test, TestSources Sources, TestImages Images) ImageHost()
    {
        var images = new TestImages();
        var sources = new TestSources(Guid.NewGuid(), TestImages.Source) { Excerpt = "Untrusted synthetic excerpt." };
        var test = new AgentUnitHost { Sources = sources, ConfigureAgents = images.Register };
        return (test, sources, images);
    }

    private static FakeChatClient ImageChat(List<object?> results, List<string?> instructions) => new(async (_, options, ct) =>
    {
        instructions.Add(options!.Instructions);
        results.Add(await Function(options, "test_named-image").InvokeAsync(new(), ct));
        return FakeChatClient.Reply("Synthetic result.");
    });

    private sealed class TestImages
    {
        public const string Citation = "Synthetic camera, snapshot captured 2026-12-26 08:00 UTC. Conditions are interpreted from the image.";
        public static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
        public static readonly TestAgentTools.NamedResource Source = new("a");

        public int ImageReads { get; set; }
        public Func<AgentToolImage?> Next { get; set; } = () => Image(Jpeg);

        public static AgentToolImage Image(byte[] bytes, string type = "image/jpeg") =>
            new(bytes, type, Citation, "https://camera.example.test/");

        public void Register(ITayOsBuilder builder)
        {
            builder.Builder.Services.AddSingleton(this);
            builder.AddAgentImageTool<ReadImage, TestAgentTools.NamedResource, TestAgentTools.Arguments, TestAgentTools.Result>(
                ImageTool, "Read a synthetic camera.", "Let this agent view synthetic images", _ => true,
                result => !string.IsNullOrWhiteSpace(result.Excerpt));
        }
    }

    private sealed class ReadImage(ITestAgentReadSource source, TestImages images)
        : IAgentToolImageHandler<TestAgentTools.NamedResource, TestAgentTools.Arguments, TestAgentTools.Result>
    {
        public async Task<TestAgentTools.Result> ReadAsync(AgentToolContext<TestAgentTools.NamedResource> context,
            TestAgentTools.Arguments arguments, CancellationToken ct) => new(await source.ReadAsync(context.OwnerId, context.Resource, ct));

        public async Task<AgentToolReply<TestAgentTools.Result>> ReadWithImageAsync(
            AgentToolContext<TestAgentTools.NamedResource> context, TestAgentTools.Arguments arguments, CancellationToken ct)
        {
            images.ImageReads++;
            return new(await ReadAsync(context, arguments, ct), images.Next());
        }
    }
}
