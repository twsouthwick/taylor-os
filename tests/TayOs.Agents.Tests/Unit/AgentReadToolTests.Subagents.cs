using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests;

public sealed partial class AgentReadToolTests
{
    private const string DelegatedTask = "Synthetic private task\nwith another line.";
    private const string DelegatedOutput = "Synthetic private reply";

    [Fact]
    public async Task TreeUsesPinnedInstructionsAndIsolatedToolsAndPublishesStepsOnlyAtCompletion()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var clock = new FakeTimeProvider();
        var started = clock.GetUtcNow();
        var leaf = PrivateNode("5", [test.Selection with { Target = test.OtherTarget }]) with { CardOutput = true };
        var root = Enumerable.Range(0, 5).Reverse().Aggregate(leaf, (child, depth) =>
            PrivateNode(depth.ToString(), depth == 0 ? [test.Selection] : [], Link("delegate_task", child)));
        var depth = 0;
        var chat = new FakeChatClient(async (messages, options, ct) =>
        {
            Assert.NotNull(options);
            Assert.Equal(true, options.AdditionalProperties![AiChatOptions.SuppressSessionJournal]);
            Assert.Equal(depth == 0, options.AdditionalProperties.ContainsKey(AiChatOptions.TurnTimeout));
            Assert.Contains("subagent replies", options.Instructions);
            Assert.EndsWith($"Pinned instructions for {depth}.", options.Instructions);
            Assert.Null(options.ResponseFormat);
            var functions = options.Tools!.Cast<AIFunction>().ToArray();
            if (depth is 0 or 5)
            {
                var read = Assert.Single(functions, function => function.Name == "test_feed");
                await read.InvokeAsync(new(), ct);
            }
            if (depth > 0)
            {
                Assert.Contains(JsonSerializer.Serialize(new { Task = DelegatedTask }), Assert.Single(messages).Text);
            }
            if (depth == 5)
            {
                Assert.Single(functions);
                clock.Advance(TimeSpan.FromSeconds(1));
                return Reply("\u0001 " + DelegatedOutput + "\t" + new string('x', 8_000));
            }

            Assert.Equal(depth == 0 ? 2 : 1, functions.Length);
            var run = Assert.Single(functions, function => function.Name == "delegate_task");
            Assert.Equal("Focus on the pinned task.", run.Description);
            Assert.False(run.JsonSchema.GetProperty("additionalProperties").GetBoolean());
            Assert.Equal("task", Assert.Single(run.JsonSchema.GetProperty("required").EnumerateArray()).GetString());
            Assert.Equal(4_000, run.JsonSchema.GetProperty("properties").GetProperty("task").GetProperty("maxLength").GetInt32());
            depth++;
            var result = Assert.IsType<JsonElement>(await run.InvokeAsync(
                new() { ["task"] = JsonSerializer.SerializeToElement(DelegatedTask) }, ct));
            if (depth == 5)
            {
                var returned = result.GetProperty("UntrustedSubagentReply").GetString()!;
                Assert.StartsWith(DelegatedOutput + " ", returned);
                Assert.Equal(8_000, returned.Length);
            }
            depth--;
            return Reply(depth == 0 ? "Root result." : DelegatedOutput);
        });

        var outcome = await test.ExecuteAsync(root, chat, clock);

        Assert.Equal("Root result.", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Equal([(test.Owner, test.Resource), (test.Owner, test.OtherResource)], test.Reads);
        var steps = outcome.Result.GetSection<AgentRunStep[]>(AgentRunTurns.StepsSection)!;
        Assert.Equal(Enumerable.Range(0, 6).Select(level => "root" + string.Concat(Enumerable.Repeat("/delegate_task", level))),
            steps.Select(step => step.Progress.Path));
        Assert.All(steps, step =>
        {
            Assert.Equal("7", step.Revision);
            Assert.Equal(AgentRunStepStatus.Completed, step.Progress.Status);
            Assert.Equal(started, step.Progress.StartedAt);
            Assert.Equal(started.AddSeconds(1), step.Progress.CompletedAt);
        });
        var leafStep = steps[^1];
        Assert.Equal(("5", 1, 1, 500), (leafStep.Progress.Title, leafStep.Progress.ToolCalls,
            leafStep.Progress.SourcesRead, leafStep.OutputExcerpt.Length));
        var leafSource = Assert.Single(leafStep.Sources);
        var combined = outcome.Result.GetSection<SourceAttribution[]>(AgentRunJobHandler.SourcesSection)!;
        Assert.Equal(2, combined.Length);
        Assert.Contains(leafSource, combined);
        Assert.Equal(13, test.Checkpoints.Count);
        var first = Assert.Single(test.Checkpoints[0].GetSection<AgentRunStepProgress[]>(AgentRunTurns.ProgressSection)!);
        Assert.Equal("root", first.Path);
        Assert.Equal(AgentRunStepStatus.Running, first.Status);
        Assert.Contains(test.Checkpoints, saved => saved.GetSection<AgentRunStepProgress[]>(AgentRunTurns.ProgressSection)!
            .Any(step => step.Path == leafStep.Progress.Path && step.Status == AgentRunStepStatus.Running && step.SourcesRead == 1));
        Assert.All(test.Checkpoints, saved =>
        {
            Assert.Empty(saved.Summaries);
            Assert.Empty(saved.Recommendations);
            Assert.Equal(2, saved.Sections!.Count);
            var json = saved.Sections[AgentRunTurns.ProgressSection].GetRawText();
            Assert.DoesNotContain("Synthetic private", json);
            Assert.DoesNotContain("Untrusted synthetic excerpt.", json);
            Assert.DoesNotContain(leafSource.Label, json);
            Assert.DoesNotContain("Revision", json);
        });
    }

    [Fact]
    public async Task PreReadDelegateGetsOnlyItsSectionsAndTheDelegatedTask()
    {
        var definition = new BuiltInAgentDefinition("plugin.delegate", "1", "Digest", "Digest a feed.", "Pinned briefing rules.",
            [new(TestAgentTools.Feed, Required: true)]) { Mode = BuiltInAgentMode.PreRead, CardOutput = true };
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed, configure: builder => builder.AddBuiltInAgent(definition));
        var root = PrivateNode("Root", [], Link("digest", test.Definitions.Snapshot(definition.Id, definition.Version, [test.Selection])));
        var chat = new FakeChatClient(async (messages, options) =>
        {
            if (options!.Tools is null)
            {
                Assert.Null(options.ResponseFormat);
                Assert.EndsWith(definition.Instructions, options.Instructions);
                var prompt = Assert.Single(messages).Text;
                Assert.Contains(JsonSerializer.Serialize(new { Task = DelegatedTask }), prompt);
                Assert.Contains("UntrustedSourceItems", prompt);
                Assert.Contains("Untrusted synthetic excerpt.", prompt);
                return Reply(DelegatedOutput);
            }
            await InvokeAsync(Delegate(options, "digest"));
            return Reply("Root result.");
        });

        var outcome = await test.ExecuteAsync(root, chat);

        var step = Assert.Single(outcome.Result.GetSection<AgentRunStep[]>(AgentRunTurns.StepsSection)!,
            step => step.Progress.Path == "root/digest");
        Assert.Equal(1, step.Progress.ToolCalls);
        Assert.Equal(1, step.Progress.SourcesRead);
        Assert.Equal("https://feed.example.test/item", Assert.Single(step.Sources).Url);
    }

    [Fact]
    public async Task SiblingDelegatesDoNotOverlapEvenWhenTheModelInvokesThemConcurrently()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var root = PrivateNode("Root", [], Link("first", PrivateNode("First", [])), Link("second", PrivateNode("Second", [])));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (options!.Tools!.Count == 0)
            {
                Interlocked.Increment(ref started);
                await release.Task.WaitAsync(ct);
                return Reply(DelegatedOutput);
            }
            var first = InvokeAsync(Delegate(options, "first"), ct).AsTask();
            var second = InvokeAsync(Delegate(options, "second"), ct).AsTask();
            Assert.Equal(1, Volatile.Read(ref started));
            Assert.False(second.IsCompleted);
            release.SetResult();
            await Task.WhenAll(first, second);
            return Reply("Root result.");
        });

        var outcome = await test.ExecuteAsync(root, chat);

        Assert.Equal(2, started);
        Assert.Equal(["root", "root/first", "root/second"], outcome.Result.GetSection<AgentRunStep[]>(AgentRunTurns.StepsSection)!
            .Select(step => step.Progress.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelegationBudgetFailsTheRunEvenWhenTheModelHandlesTheToolError(bool wholeTree)
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var root = wholeTree ? PrivateNode("Root", [],
            [.. Enumerable.Range(1, 5).Select(i => Link($"child{i}", i == 5
                ? PrivateNode("Parent", [], Link("nested", PrivateNode("Leaf", []))) : PrivateNode("Leaf", [])))])
            : PrivateNode("Root", [], Link("child", PrivateNode("Leaf", [])));
        var turns = 0;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (options!.Instructions!.EndsWith("Root.", StringComparison.Ordinal))
            {
                if (wholeTree)
                {
                    foreach (var tool in options.Tools!.Cast<AIFunction>())
                    {
                        for (var i = 0; i < 3; i++)
                        {
                            if (tool.Name == "child5" && i == 2)
                                await Assert.ThrowsAsync<JobFailedException>(() => InvokeAsync(tool, ct).AsTask());
                            else
                                await InvokeAsync(tool, ct);
                        }
                    }
                }
                else
                {
                    var tool = Delegate(options);
                    for (var i = 0; i < 3; i++) await InvokeAsync(tool, ct);
                    await Assert.ThrowsAsync<JobFailedException>(() => InvokeAsync(tool, ct).AsTask());
                }
                return Reply("The model tried to continue.");
            }

            turns++;
            if (options.Tools!.Count > 0) await InvokeAsync(Delegate(options, "nested"), ct);
            return Reply(DelegatedOutput);
        });

        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.ExecuteAsync(root, chat));

        Assert.Equal("agent_subagent_limit", error.ErrorCode);
        Assert.Contains(wholeTree ? "root/child5" : "root/child", error.Message);
        Assert.Equal(wholeTree ? 16 : 3, turns);
        Assert.Equal(1 + 2 * turns, test.Checkpoints.Count);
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
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var input = json is null ? new AIFunctionArguments { ["task"] = new string('x', 4_001) } : new(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!.ToDictionary(pair => pair.Key, pair => (object?)pair.Value));
        var root = PrivateNode("Root", [], Link("child", PrivateNode("Child", [])));
        var dispatches = 0;
        var chat = new FakeChatClient(async (_, options) =>
        {
            dispatches++;
            await Assert.ThrowsAsync<JobFailedException>(() => Delegate(options!).InvokeAsync(input).AsTask());
            return Reply("The model tried to continue.");
        });
        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.ExecuteAsync(root, chat));

        Assert.Equal("agent_subagent_contract", error.ErrorCode);
        Assert.Contains("root/child", error.Message);
        Assert.DoesNotContain("private", error.Message);
        Assert.Equal(1, dispatches);
        AssertFailedProgress(test);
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
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var root = PrivateNode("Root", [], Link("child", PrivateNode("Child", [test.Selection])));
        var chat = new FakeChatClient(async (_, options) =>
        {
            if (options!.Instructions!.EndsWith("Root.", StringComparison.Ordinal))
            {
                await Assert.ThrowsAsync<JobFailedException>(() => InvokeAsync(Delegate(options)).AsTask());
                return Reply("The model tried to continue.");
            }
            var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(options.Tools!));
            switch (scenario)
            {
                case "inference": throw new InvalidOperationException(DelegatedOutput);
                case "authorization": throw new JobFailedException("agent_inference_disabled", DelegatedOutput);
                case "empty": return Reply("\r\n\u0001");
                case "result": test.ReadText = () => new string('x', 16 * 1024); break;
            }
            var args = scenario == "arguments" ? new AIFunctionArguments { ["limit"] = new string('x', 4 * 1024) } : new();
            for (var i = 0; i < calls; i++)
            {
                try { await tool.InvokeAsync(args); }
                catch (JobFailedException) { break; }
            }
            return Reply("The model tried to continue.");
        });

        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.ExecuteAsync(root, chat));

        Assert.Equal(code, error.ErrorCode);
        Assert.Contains("root/child", error.Message);
        Assert.DoesNotContain(DelegatedOutput, error.Message);
        Assert.Equal(reads, test.Reads.Count);
        Assert.Equal(calls, AssertFailedProgress(test).ToolCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EveryNodeRequiresApprovalAndIsRecheckedBeforeAnotherDelegateDispatches(bool removeApproval)
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var root = PrivateNode("Root", [], Link("first", PrivateNode("First", [])),
            Link("second", PrivateNode("Second", [test.Selection])));
        var dispatches = 0;
        var chat = new FakeChatClient(async (_, options) =>
        {
            dispatches++;
            test.GrantRevision = null;
            await Assert.ThrowsAsync<JobFailedException>(() => InvokeAsync(Delegate(options!, "first")).AsTask());
            return Reply("The model tried to continue.");
        });

        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.ExecuteAsync(root, chat, approve:
            approval => removeApproval ? approval with { Nodes = approval.Nodes[..^1] } : approval));

        Assert.Equal(removeApproval ? "agent_run_not_authorized" : "agent_subagent_access", error.ErrorCode);
        Assert.Equal(removeApproval ? 0 : 1, dispatches);
        if (!removeApproval)
        {
            Assert.Contains("root/second", error.Message);
        }
        Assert.Empty(test.Reads);
    }

    [Fact]
    public async Task ACompletedDelegatesAccessIsRecheckedBeforeFinalPublication()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var root = PrivateNode("Root", [], Link("child", PrivateNode("Child", [test.Selection])));
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (options!.Instructions!.EndsWith("Root.", StringComparison.Ordinal))
            {
                await InvokeAsync(Delegate(options), ct);
                test.GrantRevision = null;
                return Reply("Root result.");
            }
            var tool = Assert.IsAssignableFrom<AIFunction>(Assert.Single(options.Tools!));
            await tool.InvokeAsync(new(), ct);
            return Reply(DelegatedOutput);
        });

        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.ExecuteAsync(root, chat));

        Assert.Equal("agent_subagent_access", error.ErrorCode);
        Assert.Contains("root/child", error.Message);
        Assert.All(test.Checkpoints, saved => Assert.DoesNotContain(DelegatedOutput, JsonSerializer.Serialize(saved)));
    }

    [Fact]
    public async Task ATransientChildBindingErrorFailsClosedWithTheChildPathBeforeInference()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var root = PrivateNode("Root", [test.Selection], Link("child", PrivateNode("Child", [test.Selection with { Target = test.OtherTarget }])));
        var dispatches = 0;
        var chat = new FakeChatClient((_, _) =>
        {
            dispatches++;
            return Task.FromResult(Reply(DelegatedOutput));
        });

        var error = await Assert.ThrowsAsync<JobFailedException>(() => test.ExecuteAsync(root, chat, approve: approval =>
        {
            test.OtherGrantError = new Npgsql.NpgsqlException(DelegatedOutput, new TimeoutException());
            return approval;
        }));

        Assert.Equal("agent_subagent_access", error.ErrorCode);
        Assert.Contains("'root/child'", error.Message);
        Assert.DoesNotContain(DelegatedOutput, error.Message);
        Assert.Equal(0, dispatches);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WholeTreeAndNestedTurnHaveIndependentDeadlines(bool wholeTree)
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var root = PrivateNode("Root", [], Link("child", PrivateNode("Child", [])));
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stall = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var limits = new AgentRunOptions
        {
            AllowHostedInference = true, RunTimeout = TimeSpan.FromSeconds(2), TreeRunTimeout = TimeSpan.FromSeconds(5)
        };
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (!wholeTree && options!.Tools!.Count > 0)
            {
                await InvokeAsync(Delegate(options), ct);
                return Reply("Root result.");
            }
            entered.SetResult(ct);
            return await stall.Task; // Uncooperative inference must not keep the job alive.
        });

        try
        {
            var run = test.ExecuteAsync(root, chat, clock, limits,
                loadSnapshot: wholeTree ? () => clock.Advance(limits.RunTimeout) : null);
            var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(limits.RunTimeout);
            if (wholeTree)
            {
                Assert.False(token.IsCancellationRequested);
                clock.Advance(limits.TreeRunTimeout - limits.RunTimeout * 2);
            }
            var error = await Assert.ThrowsAsync<JobFailedException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(wholeTree ? "agent_tree_timeout" : "agent_subagent_timeout", error.ErrorCode);
            Assert.True(token.IsCancellationRequested);
            if (!wholeTree)
            {
                Assert.Contains("root/child", error.Message);
                AssertFailedProgress(test);
            }
        }
        finally
        {
            stall.SetResult(Reply("Too late."));
        }
    }

    [Fact]
    public async Task ExpiredParentTurnIdentifiesTheParentRatherThanTheInterruptedDescendant()
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var root = PrivateNode("Root", [], Link("child", PrivateNode("Child", [], Link("nested", PrivateNode("Leaf", [])))));
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limits = new AgentRunOptions { AllowHostedInference = true, RunTimeout = TimeSpan.FromSeconds(2) };
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (options!.Tools!.Count == 0)
            {
                entered.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, clock, ct);
            }
            else if (options.Instructions!.EndsWith("Root.", StringComparison.Ordinal))
            {
                await InvokeAsync(Delegate(options), ct);
            }
            else
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                await InvokeAsync(Delegate(options, "nested"), ct);
            }
            return Reply(DelegatedOutput);
        });

        var run = test.ExecuteAsync(root, chat, clock, limits);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(1));

        var error = await Assert.ThrowsAsync<JobFailedException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("agent_subagent_timeout", error.ErrorCode);
        Assert.Contains("'root/child'", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADelegateFailureStopsParentInferenceAndReadsEvenWhenTheModelDoesNotExit(bool leaseLost)
    {
        await using var test = await Harness.OpenAsync(TestAgentTools.Feed);
        var root = PrivateNode("Root", [test.Selection], Link("child", PrivateNode("Child", [])));
        var clock = new FakeTimeProvider();
        var stop = new TaskCompletionSource<ChatResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentReadDenied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (options!.Tools!.Count == 0) return Reply("");
            try
            {
                test.AcceptCheckpoint = !leaseLost;
                await InvokeAsync(Delegate(options), ct);
            }
            catch (Exception exception) when (exception is OperationCanceledException or JobFailedException)
            {
                var read = Delegate(options, "test_feed");
                try
                {
                    await read.InvokeAsync(new()); // A misbehaving parent supplies no cancellation token.
                    parentReadDenied.TrySetResult(false);
                }
                catch (OperationCanceledException)
                {
                    parentReadDenied.TrySetResult(ct.IsCancellationRequested);
                }
            }
            return await stop.Task;
        });

        try
        {
            var run = test.ExecuteAsync(root, chat, clock);
            if (leaseLost)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Single(test.Checkpoints);
            }
            else
            {
                var error = await Assert.ThrowsAsync<JobFailedException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal("agent_subagent_output", error.ErrorCode);
                Assert.Contains("'root/child'", error.Message);
                AssertFailedProgress(test);
            }
            Assert.True(await parentReadDenied.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Empty(test.Reads);
        }
        finally
        {
            stop.TrySetResult(Reply("The model tried to continue."));
        }
    }

    private static AgentRunStepProgress AssertFailedProgress(Harness test)
    {
        var saved = test.Checkpoints[^1];
        Assert.Null(saved.GetSection<AgentRunStep[]>(AgentRunTurns.StepsSection));
        var step = Assert.Single(saved.GetSection<AgentRunStepProgress[]>(AgentRunTurns.ProgressSection)!,
            step => step.Path == "root/child");
        Assert.Equal(AgentRunStepStatus.Failed, step.Status);
        return step;
    }

    private static AgentDefinitionSnapshot PrivateNode(string title, AgentRunToolSelection[] tools, params AgentSubagentSnapshot[] children) =>
        new($"private:{Guid.NewGuid():N}", "7", $"Pinned instructions for {title}.", tools) { PrivateTitle = title, Subagents = children };

    private static AgentSubagentSnapshot Link(string name, AgentDefinitionSnapshot node) => new(name, "Focus on the pinned task.", node);

    private static ChatResponse Reply(string text) => new(new ChatMessage(ChatRole.Assistant, text));

    private static AIFunction Delegate(ChatOptions options, string name = "child") =>
        Assert.Single(options.Tools!.Cast<AIFunction>(), tool => tool.Name == name);

    private static ValueTask<object?> InvokeAsync(AIFunction function, CancellationToken ct = default) =>
        function.InvokeAsync(new() { ["task"] = DelegatedTask }, ct);
}
