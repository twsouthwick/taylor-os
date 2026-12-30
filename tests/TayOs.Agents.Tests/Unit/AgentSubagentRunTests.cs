using System.Text.Json;
using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;
using Xunit;
using static TayOs.Tests.Unit.PrivateAgentRuns;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentSubagentRunTests
{
    [Fact]
    public async Task TreeUsesPinnedInstructionsAndIsolatedToolsAndPublishesStepsOnlyAtCompletion()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var rootFeed = new AgentFeedResource(Guid.NewGuid());
        var leafFeed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, rootFeed, leafFeed) { Excerpt = "Untrusted synthetic excerpt." };
        var test = new AgentUnitHost { Sources = sources };
        var depth = 0;
        var failures = new List<string>();
        string? returned = null;
        var chat = new FakeChatClient(async (messages, options, ct) =>
        {
            var functions = options!.Tools!.OfType<AIFunction>().ToArray();
            void Expect(bool condition, string failure)
            {
                if (!condition)
                {
                    failures.Add($"{depth}: {failure}");
                }
            }
            Expect(options.AdditionalProperties![AiChatOptions.SuppressSessionJournal] is true, "journal");
            Expect(options.AdditionalProperties.ContainsKey(AiChatOptions.TurnTimeout) == (depth == 0), "turn timeout");
            Expect(options.Instructions!.Contains("subagent replies", StringComparison.Ordinal), "subagent instructions");
            Expect(IsNode(options, depth.ToString()), "pinned instructions");
            Expect(options.ResponseFormat is null, "response format");
            Expect(depth == 0 || messages.Single().Text.Contains(JsonSerializer.Serialize(new { Task = DelegatedTask })), "task");
            if (depth is 0 or 5)
            {
                await Function(options, "test_feed").InvokeAsync(new(), ct);
            }
            if (depth == 5)
            {
                Expect(functions.Length == 1, "leaf tools");
                test.Time.Advance(TimeSpan.FromSeconds(1));
                return FakeChatClient.Reply("\u0001 " + DelegatedOutput + "\t" + new string('x', 8_000));
            }
            Expect(functions.Length == (depth == 0 ? 2 : 1), "tools");
            var run = Function(options, "delegate_task");
            Expect(run.Description == "Focus on the pinned task.", "description");
            Expect(!run.JsonSchema.GetProperty("additionalProperties").GetBoolean(), "additional properties");
            Expect(run.JsonSchema.GetProperty("required").EnumerateArray().Single().GetString() == "task", "required");
            Expect(run.JsonSchema.GetProperty("properties").GetProperty("task").GetProperty("maxLength").GetInt32() == 4_000, "max length");
            depth++;
            var result = (JsonElement)(await DelegateAsync(run, ct))!;
            if (depth == 5)
            {
                returned = result.GetProperty("UntrustedSubagentReply").GetString();
            }
            depth--;
            return FakeChatClient.Reply(depth == 0 ? "Root result." : DelegatedOutput);
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        await user.Agents.PrivateAgents.SaveAsync(new PrivateAgentDraft(null, null, "5", Instructions("5"), [Tool(TestAgentTools.Feed, leafFeed)])
        {
            CardOutput = true
        }, default);
        var node = (await user.Agents.PrivateAgents.LoadAsync(default)).Agents.Single(card => card.Draft.Title == "5").Draft;
        for (var level = 4; level >= 0; level--)
        {
            node = await SaveAsync(user, level.ToString(), level == 0 ? [Tool(TestAgentTools.Feed, rootFeed)] : [], ("delegate_task", node));
        }
        var run = await StartAsync(test, host, user, jobs, node);
        var started = test.Time.GetUtcNow();

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Empty(failures);
        Assert.Equal(WorkItemStatus.Completed, outcome.Status);
        Assert.StartsWith(DelegatedOutput + " ", returned);
        Assert.Equal(8_000, returned!.Length);
        Assert.Equal([(owner, (AgentToolResource)rootFeed), (owner, leafFeed)], sources.Reads);
        var detail = (await user.Agents.History.ReadAsync(run, default))!;
        Assert.Equal("Root result.", detail.Result!.Text);
        var nodes = Chain(detail.Tree!).ToArray();
        Assert.Equal(["0", "1", "2", "3", "4", "5"], nodes.Select(item => item.Title));
        Assert.All(nodes, item =>
        {
            var call = Assert.Single(item.Calls);
            Assert.Equal((AgentRunCallStatus.Completed, started, started.AddSeconds(1)), (call.Status, call.StartedAt, call.CompletedAt));
        });
        var leaf = Assert.Single(nodes[^1].Calls);
        Assert.Equal((1, 1, 500), (leaf.ToolCalls, leaf.SourceCount, leaf.OutputExcerpt!.Length));
        var leafSource = Assert.Single(leaf.Sources);
        Assert.Equal(2, detail.Result.Sources.Count);
        Assert.Contains(leafSource, detail.Result.Sources);
        Assert.NotEmpty(jobs.Checkpoints);
        Assert.All(jobs.Checkpoints, saved =>
        {
            Assert.Empty(saved.Summaries);
            Assert.Empty(saved.Recommendations);
            var json = JsonSerializer.Serialize(saved);
            Assert.DoesNotContain("Synthetic private", json);
            Assert.DoesNotContain("Untrusted synthetic excerpt.", json);
            Assert.DoesNotContain(leafSource.Label, json);
            Assert.DoesNotContain("Revision", json);
        });
    }

    [Fact]
    public async Task PreReadDelegateGetsOnlyItsSectionsAndTheDelegatedTask()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var definition = new BuiltInAgentDefinition("plugin.delegate", "1", "Digest", "Digest a feed.", "Pinned briefing rules.",
            [new(TestAgentTools.Feed, Required: true)]) { Mode = BuiltInAgentMode.PreRead, CardOutput = true };
        var sources = new TestSources(owner, feed) { Excerpt = "Untrusted synthetic excerpt." };
        var test = new AgentUnitHost { Sources = sources, BuiltIns = [AgentUnitHost.Agent, definition] };
        var prompts = new List<(string Prompt, ChatOptions Options)>();
        var chat = new FakeChatClient(async (messages, options, ct) =>
        {
            if (options!.Tools is null)
            {
                prompts.Add((messages.Single().Text, options));
                return FakeChatClient.Reply(DelegatedOutput);
            }
            await DelegateAsync(Function(options, "digest"), ct);
            return FakeChatClient.Reply("Root result.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var card = (await user.Agents.BuiltIn.LoadAsync(default)).Agents.Single(agent => agent.Id == definition.Id);
        await user.Agents.PrivateAgents.SaveAsync(new PrivateAgentDraft(null, null, "Root", Instructions("Root"), [])
        {
            Subagents = [new AgentSubagentDraft("digest", "Focus on the pinned task.", definition.Id, definition.Version)
            {
                BuiltInFingerprint = card.Fingerprint,
                Sources = new Dictionary<string, string> { [TestAgentTools.Feed] = TestSources.Value(feed) }
            }]
        }, default);
        var root = (await user.Agents.PrivateAgents.LoadAsync(default)).Agents.Single(agent => agent.Draft.Title == "Root").Draft;
        var run = await StartAsync(test, host, user, jobs, root);

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal(WorkItemStatus.Completed, outcome.Status);
        var (prompt, options) = Assert.Single(prompts);
        Assert.Null(options.ResponseFormat);
        Assert.EndsWith(definition.Instructions, options.Instructions);
        Assert.Contains(JsonSerializer.Serialize(new { Task = DelegatedTask }), prompt);
        Assert.Contains("UntrustedSourceItems", prompt);
        Assert.Contains("Untrusted synthetic excerpt.", prompt);
        var call = Assert.Single((await user.Agents.History.ReadAsync(run, default))!.Tree!.Children.Single().Calls);
        Assert.Equal((1, 1), (call.ToolCalls, call.SourceCount));
        Assert.Equal("https://feed.example.test/item", Assert.Single(call.Sources).Url);
    }

    [Fact]
    public async Task SiblingDelegatesDoNotOverlapEvenWhenTheModelInvokesThemConcurrently()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new TestSources(owner) };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var overlapped = false;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (options!.Tools!.Count == 0)
            {
                Interlocked.Increment(ref started);
                await release.Task.WaitAsync(ct);
                return FakeChatClient.Reply(DelegatedOutput);
            }
            var first = DelegateAsync(Function(options, "first"), ct).AsTask();
            var second = DelegateAsync(Function(options, "second"), ct).AsTask();
            overlapped = Volatile.Read(ref started) != 1 || second.IsCompleted;
            release.SetResult();
            await Task.WhenAll(first, second);
            return FakeChatClient.Reply("Root result.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var first = await SaveAsync(user, "First", []);
        var second = await SaveAsync(user, "Second", []);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [], ("first", first), ("second", second)));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal(WorkItemStatus.Completed, outcome.Status);
        Assert.False(overlapped);
        Assert.Equal(2, started);
        var tree = (await user.Agents.History.ReadAsync(run, default))!.Tree!;
        Assert.Equal(["First", "Second"], tree.Children.Select(child => child.Title));
        Assert.All(tree.Children, child => Assert.Equal(AgentRunCallStatus.Completed, Assert.Single(child.Calls).Status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelegationBudgetFailsTheRunEvenWhenTheModelHandlesTheToolError(bool wholeTree)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new TestSources(owner) };
        var turns = 0;
        var rejected = new List<string>();
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (IsNode(options, "Root"))
            {
                foreach (var tool in options!.Tools!.OfType<AIFunction>())
                {
                    for (var call = 0; call < (wholeTree ? 3 : 4); call++)
                    {
                        if (await Record.ExceptionAsync(async () => await DelegateAsync(tool, ct)) is JobFailedException failed)
                        {
                            rejected.Add($"{tool.Name}:{call}:{failed.ErrorCode}");
                        }
                    }
                }
                return FakeChatClient.Reply("The model tried to continue.");
            }
            turns++;
            if (options!.Tools!.Count > 0)
            {
                await DelegateAsync(Function(options, "nested"), ct);
            }
            return FakeChatClient.Reply(DelegatedOutput);
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var leaf = await SaveAsync(user, "Leaf", []);
        var root = wholeTree
            ? await SaveAsync(user, "Root", [], [.. Enumerable.Range(1, 4).Select(i => ($"child{i}", leaf)),
                ("child5", await SaveAsync(user, "Parent", [], ("nested", leaf)))])
            : await SaveAsync(user, "Root", [], ("child", leaf));
        var run = await StartAsync(test, host, user, jobs, root);

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_subagent_limit"), (outcome.Status, outcome.Error));
        Assert.Contains(wholeTree ? "root/child5" : "root/child", outcome.Message);
        Assert.Equal([wholeTree ? "child5:2:agent_subagent_limit" : "child:3:agent_subagent_limit"], rejected);
        Assert.Equal(wholeTree ? 16 : 3, turns);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"task":123}""")]
    [InlineData("""{"Task":"private"}""")]
    [InlineData("""{"task":"private","extra":true}""")]
    [InlineData("""{"task":"\r\n "}""")]
    [InlineData("""{"task":"private\ttext"}""")]
    [InlineData(null)]
    public async Task InvalidDelegatedTaskFailsWithoutDispatchOrDisclosure(string? json)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new TestSources(owner) };
        var arguments = json is null ? new AIFunctionArguments { ["task"] = new string('x', 4_001) } : new(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(pair => pair.Key, pair => (object?)pair.Value));
        var dispatches = 0;
        Exception? rejected = null;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            dispatches++;
            rejected = await Record.ExceptionAsync(async () => await Function(options, "child").InvokeAsync(arguments, ct));
            return FakeChatClient.Reply("The model tried to continue.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var child = await SaveAsync(user, "Child", []);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [], ("child", child)));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.IsType<JobFailedException>(rejected);
        Assert.Equal((WorkItemStatus.Failed, "agent_subagent_contract"), (outcome.Status, outcome.Error));
        Assert.Contains("root/child", outcome.Message);
        Assert.DoesNotContain("private", outcome.Message);
        Assert.Equal(1, dispatches);
        Assert.Equal(AgentRunCallStatus.Failed, (await user.Agents.History.ReadAsync(run, default))!.Tree!.Children.Single().Status);
    }

    [Theory]
    [InlineData("calls", "agent_subagent_limit", 25, 24)]
    [InlineData("result", "agent_subagent_limit", 1, 1)]
    [InlineData("arguments", "agent_subagent_contract", 1, 0)]
    [InlineData("empty", "agent_subagent_output", 0, 0)]
    [InlineData("inference", "agent_subagent_inference", 0, 0)]
    [InlineData("authorization", "agent_subagent_authorization", 0, 0)]
    public async Task DelegateFailureIsNodeSpecificAndDoesNotPublishPartialOutput(string scenario, string code, int calls, int reads)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed) { Excerpt = scenario == "result" ? new string('x', 16 * 1024) : "Synthetic excerpt." };
        var test = new AgentUnitHost { Sources = sources };
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (IsNode(options, "Root"))
            {
                await Record.ExceptionAsync(async () => await DelegateAsync(Function(options, "child"), ct));
                return FakeChatClient.Reply("The model tried to continue.");
            }
            switch (scenario)
            {
                case "inference": throw new InvalidOperationException(DelegatedOutput);
                case "authorization": throw new JobFailedException("agent_inference_disabled", DelegatedOutput);
                case "empty": return FakeChatClient.Reply("\r\n\u0001");
            }
            var tool = Function(options, "test_feed");
            var arguments = scenario == "arguments" ? new AIFunctionArguments { ["limit"] = new string('x', 4 * 1024) } : new();
            for (var call = 0; call < calls; call++)
            {
                if (await Record.ExceptionAsync(async () => await tool.InvokeAsync(arguments, ct)) is JobFailedException)
                {
                    break;
                }
            }
            return FakeChatClient.Reply("The model tried to continue.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var child = await SaveAsync(user, "Child", [Tool(TestAgentTools.Feed, feed)]);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [], ("child", child)));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, code), (outcome.Status, outcome.Error));
        Assert.Contains("root/child", outcome.Message);
        Assert.DoesNotContain(DelegatedOutput, outcome.Message);
        Assert.Equal(reads, sources.Reads.Count);
        var detail = (await user.Agents.History.ReadAsync(run, default))!;
        Assert.Null(detail.Result);
        Assert.Equal(AgentRunCallStatus.Failed, detail.Tree!.Children.Single().Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryNodeRequiresApprovalAndIsRecheckedBeforeAnotherDelegateDispatches(bool removeApproval)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed);
        var test = new AgentUnitHost { Sources = sources };
        var dispatches = 0;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            dispatches++;
            sources.Revision = null;
            await Record.ExceptionAsync(async () => await DelegateAsync(Function(options, "first"), ct));
            return FakeChatClient.Reply("The model tried to continue.");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var first = await SaveAsync(user, "First", []);
        var second = await SaveAsync(user, "Second", [Tool(TestAgentTools.Feed, feed)]);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [], ("first", first), ("second", second)));
        if (removeApproval)
        {
            jobs.EditInput(run, input => input["Authorization"]!["Nodes"]!.AsArray().RemoveAt(2));
        }

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, removeApproval ? "agent_run_not_authorized" : "agent_subagent_access"),
            (outcome.Status, outcome.Error));
        Assert.Equal(removeApproval ? 0 : 1, dispatches);
        Assert.Contains(removeApproval ? "" : "root/second", outcome.Message);
        Assert.Empty(sources.Reads);
    }

    [Fact]
    public async Task ACompletedDelegatesAccessIsRecheckedBeforeFinalPublication()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed);
        var test = new AgentUnitHost { Sources = sources };
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (IsNode(options, "Root"))
            {
                await DelegateAsync(Function(options, "child"), ct);
                sources.Revision = null;
                return FakeChatClient.Reply("Root result.");
            }
            await Function(options, "test_feed").InvokeAsync(new(), ct);
            return FakeChatClient.Reply(DelegatedOutput);
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var child = await SaveAsync(user, "Child", [Tool(TestAgentTools.Feed, feed)]);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [], ("child", child)));

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_subagent_access"), (outcome.Status, outcome.Error));
        Assert.Contains("root/child", outcome.Message);
        Assert.Null((await user.Agents.History.ReadAsync(run, default))!.Result);
        Assert.All(jobs.Checkpoints, saved => Assert.DoesNotContain(DelegatedOutput, JsonSerializer.Serialize(saved)));
    }

    [Fact]
    public async Task ATransientChildBindingErrorFailsClosedWithTheChildPathBeforeInference()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var rootFeed = new AgentFeedResource(Guid.NewGuid());
        var childFeed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, rootFeed, childFeed);
        var test = new AgentUnitHost { Sources = sources, IsTransient = exception => exception is TimeoutException };
        var chat = new ScriptedChatClient(DelegatedOutput);
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var child = await SaveAsync(user, "Child", [Tool(TestAgentTools.Feed, childFeed)]);
        var root = await SaveAsync(user, "Root", [Tool(TestAgentTools.Feed, rootFeed)], ("child", child));
        var run = await StartAsync(test, host, user, jobs, root);
        sources.DuringResolve = (resource, _) =>
            resource == childFeed ? throw new TimeoutException(DelegatedOutput) : Task.CompletedTask;

        // Act
        var outcome = await jobs.RunAsync(run);

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_subagent_access"), (outcome.Status, outcome.Error));
        Assert.Contains("'root/child'", outcome.Message);
        Assert.DoesNotContain(DelegatedOutput, outcome.Message);
        Assert.Empty(chat.Runs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WholeTreeAndNestedTurnHaveIndependentDeadlines(bool wholeTree)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed);
        var runTimeout = TimeSpan.FromSeconds(2);
        var treeTimeout = TimeSpan.FromSeconds(5);
        var test = new AgentUnitHost { Sources = sources, ConfigureAgents = Deadlines(runTimeout, treeTimeout) };
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stall = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (!wholeTree && IsNode(options, "Root"))
            {
                await DelegateAsync(Function(options, "child"), ct);
                return FakeChatClient.Reply("Root result.");
            }
            entered.SetResult(ct);
            // Uncooperative inference must not keep the job alive.
            return await stall.Task;
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var child = await SaveAsync(user, "Child", []);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [Tool(TestAgentTools.Feed, feed)], ("child", child)));
        // The whole tree's deadline starts before its sources are bound.
        sources.DuringResolve = (_, _) =>
        {
            if (wholeTree)
            {
                test.Time.Advance(runTimeout);
            }
            return Task.CompletedTask;
        };

        // Act
        var running = jobs.RunAsync(run);
        var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        test.Time.Advance(runTimeout);
        var cancelledAtTurnTimeout = token.IsCancellationRequested;
        test.Time.Advance(wholeTree ? treeTimeout - runTimeout * 2 : TimeSpan.Zero);
        var outcome = await running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        stall.SetResult(FakeChatClient.Reply("Too late."));
        Assert.Equal(!wholeTree, cancelledAtTurnTimeout);
        Assert.True(token.IsCancellationRequested);
        Assert.Equal((WorkItemStatus.Failed, wholeTree ? "agent_tree_timeout" : "agent_subagent_timeout"), (outcome.Status, outcome.Error));
        Assert.Contains(wholeTree ? "" : "root/child", outcome.Message);
    }

    [Fact]
    public async Task ExpiredParentTurnIdentifiesTheParentRatherThanTheInterruptedDescendant()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var test = new AgentUnitHost { Sources = new TestSources(owner), ConfigureAgents = Deadlines(TimeSpan.FromSeconds(2), null) };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (options!.Tools!.Count == 0)
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, test.Time, ct);
            }
            else if (IsNode(options, "Root"))
            {
                await DelegateAsync(Function(options, "child"), ct);
            }
            else
            {
                test.Time.Advance(TimeSpan.FromSeconds(1));
                await DelegateAsync(Function(options, "nested"), ct);
            }
            return FakeChatClient.Reply(DelegatedOutput);
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var leaf = await SaveAsync(user, "Leaf", []);
        var child = await SaveAsync(user, "Child", [], ("nested", leaf));
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [], ("child", child)));

        // Act
        var running = jobs.RunAsync(run);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        test.Time.Advance(TimeSpan.FromSeconds(1));
        var outcome = await running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal((WorkItemStatus.Failed, "agent_subagent_timeout"), (outcome.Status, outcome.Error));
        Assert.Contains("'root/child'", outcome.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADelegateFailureStopsParentInferenceAndReadsEvenWhenTheModelDoesNotExit(bool leaseLost)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed);
        var test = new AgentUnitHost { Sources = sources };
        var stop = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentReadDenied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AgentJobs? queue = null;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (options!.Tools!.Count == 0)
            {
                return FakeChatClient.Reply("");
            }
            queue!.AcceptCheckpoints = !leaseLost;
            if (await Record.ExceptionAsync(async () => await DelegateAsync(Function(options, "child"), ct))
                is OperationCanceledException or JobFailedException)
            {
                // A misbehaving parent supplies no cancellation token.
                var read = await Record.ExceptionAsync(async () => await Function(options, "test_feed").InvokeAsync(new()));
                parentReadDenied.TrySetResult(read is OperationCanceledException && ct.IsCancellationRequested);
            }
            return await stop.Task;
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        queue = jobs;
        var child = await SaveAsync(user, "Child", []);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [Tool(TestAgentTools.Feed, feed)], ("child", child)));

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            var outcome = await jobs.RunAsync(run).WaitAsync(TimeSpan.FromSeconds(10));
            throw new JobFailedException(outcome.Error!, outcome.Message);
        });

        // Assert
        stop.TrySetResult(FakeChatClient.Reply("The model tried to continue."));
        if (leaseLost)
        {
            Assert.IsAssignableFrom<OperationCanceledException>(error);
        }
        else
        {
            var failed = Assert.IsType<JobFailedException>(error);
            Assert.Equal("agent_subagent_output", failed.ErrorCode);
            Assert.Contains("'root/child'", failed.Message);
        }
        Assert.True(await parentReadDenied.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(sources.Reads);
    }

    private static Action<ITayOsBuilder> Deadlines(TimeSpan run, TimeSpan? tree) => tayOs =>
    {
        tayOs.Builder.Configuration["AgentRuns:RunTimeout"] = run.ToString();
        if (tree is { } treeTimeout)
        {
            tayOs.Builder.Configuration["AgentRuns:TreeRunTimeout"] = treeTimeout.ToString();
        }
    };

    private static IEnumerable<AgentRunNode> Chain(AgentRunNode node)
    {
        for (var current = node; current is not null; current = current.Children.SingleOrDefault())
        {
            yield return current;
        }
    }
}
