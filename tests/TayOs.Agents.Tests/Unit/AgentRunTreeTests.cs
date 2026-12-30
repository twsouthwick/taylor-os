using TayOs.Testing.Fakes;
using TayOs.Testing.Plugin;
using Xunit;
using static TayOs.Tests.Unit.PrivateAgentRuns;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentRunTreeTests
{
    [Fact]
    public async Task ARunningTreeShowsOnlyCheckpointMetadataAndHighlightsTheDeepestRunningCall()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var feed = new AgentFeedResource(Guid.NewGuid());
        var sources = new TestSources(owner, feed) { Excerpt = "Private excerpt." };
        var test = new AgentUnitHost { Sources = sources };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (IsNode(options, "Root"))
            {
                await DelegateAsync(Function(options, "first"), ct);
                return FakeChatClient.Reply("Root result.");
            }
            await Function(options, "test_feed").InvokeAsync(new(), ct);
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            return FakeChatClient.Reply(DelegatedOutput);
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, owner);
        var first = await SaveAsync(user, "First", [Tool(TestAgentTools.Feed, feed)]);
        var second = await SaveAsync(user, "Second", []);
        var run = await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [], ("first", first), ("second", second)));
        var running = jobs.RunAsync(run);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        var tree = (await user.Agents.History.ReadAsync(run, default))!.Tree!;

        // Assert
        release.SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(tree.Working);
        Assert.True(tree.Children[0].Working);
        Assert.Equal(AgentRunCallStatus.NotCalled, tree.Children[1].Status);
        var call = Assert.Single(tree.Children[0].Calls);
        Assert.Equal((AgentRunCallStatus.Running, 1), (call.Status, call.SourceCount));
        Assert.Null(call.ToolCalls);
        Assert.Null(call.OutputExcerpt);
        Assert.Empty(call.Sources);
    }

    [Fact]
    public async Task CompletedCallsKeepTheirOrderAndCapTheirOutput()
    {
        // Arrange
        var (test, feed) = Host();
        var calls = 0;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (IsNode(options, "Root"))
            {
                await DelegateAsync(Function(options, "first"), ct);
                test.Time.Advance(TimeSpan.FromSeconds(1));
                await DelegateAsync(Function(options, "first"), ct);
                return FakeChatClient.Reply("Root result.");
            }
            await Function(options, "test_feed").InvokeAsync(new(), ct);
            return FakeChatClient.Reply(++calls == 1 ? new string('a', 501) : "Second");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, test.Sources!.Owner);
        var run = await StartTreeAsync(test, host, user, jobs, feed);
        var started = test.Time.GetUtcNow();
        await jobs.RunAsync(run);

        // Act
        var tree = (await user.Agents.History.ReadAsync(run, default))!.Tree!;

        // Assert
        Assert.Collection(tree.Children[0].Calls,
            call =>
            {
                Assert.Equal(started, call.StartedAt);
                Assert.Equal($"Feed: {feed.FeedId}", Assert.Single(call.Sources).Label);
                Assert.Equal(500, call.OutputExcerpt!.Length);
                Assert.Equal(1, call.ToolCalls);
            },
            call =>
            {
                Assert.Equal(started.AddSeconds(1), call.StartedAt);
                Assert.Equal("Second", call.OutputExcerpt);
            });
        Assert.Equal(AgentRunCallStatus.NotCalled, tree.Children[1].Status);
    }

    [Fact]
    public async Task AFailedRunKeepsOnlyTheMetadataOfItsCalls()
    {
        // Arrange
        var (test, feed) = Host();
        var calls = 0;
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (IsNode(options, "Root"))
            {
                await DelegateAsync(Function(options, "first"), ct);
                await Record.ExceptionAsync(async () => await DelegateAsync(Function(options, "first"), ct));
                return FakeChatClient.Reply("Root result.");
            }
            await Function(options, "test_feed").InvokeAsync(new(), ct);
            return FakeChatClient.Reply(++calls == 1 ? DelegatedOutput : "");
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, test.Sources!.Owner);
        var run = await StartTreeAsync(test, host, user, jobs, feed);
        await jobs.RunAsync(run);

        // Act
        var tree = (await user.Agents.History.ReadAsync(run, default))!.Tree!;

        // Assert
        Assert.Equal(AgentRunCallStatus.Failed, tree.Children[0].Status);
        Assert.Equal([AgentRunCallStatus.Completed, AgentRunCallStatus.Failed], tree.Children[0].Calls.Select(call => call.Status));
        Assert.All(tree.Children[0].Calls, call =>
        {
            Assert.Equal(1, call.SourceCount);
            Assert.Empty(call.Sources);
            Assert.Null(call.OutputExcerpt);
            Assert.Null(call.ToolCalls);
        });
    }

    [Fact]
    public async Task ASingleNodeRunWithoutProgressDoesNotReportZeroSources()
    {
        // Arrange
        var test = new AgentUnitHost();
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, new ScriptedChatClient(new InvalidOperationException("Synthetic failure.")));
        var start = await user.Agents.BuiltIn.StartAsync(AgentUnitHost.Agent.Id, AgentUnitHost.Agent.Version,
            new Dictionary<string, string>(), true, default);
        await jobs.RunAsync(start.RunId!.Value);

        // Act
        var tree = (await user.Agents.History.ReadAsync(start.RunId.Value, default))!.Tree!;

        // Assert
        Assert.Null(Assert.Single(tree.Calls).SourceCount);
    }

    [Fact]
    public async Task AFinalAccessFailureMarksTheNamedNodeWithoutChangingItsCompletedCall()
    {
        // Arrange
        var (test, feed) = Host();
        var chat = new FakeChatClient(async (_, options, ct) =>
        {
            if (IsNode(options, "Root"))
            {
                await DelegateAsync(Function(options, "first"), ct);
                test.Sources!.Revision = null;
                return FakeChatClient.Reply("Root result.");
            }
            await Function(options, "test_feed").InvokeAsync(new(), ct);
            return FakeChatClient.Reply(DelegatedOutput);
        });
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat, test.Sources!.Owner);
        var run = await StartTreeAsync(test, host, user, jobs, feed);
        await jobs.RunAsync(run);

        // Act
        var detail = (await user.Agents.History.ReadAsync(run, default))!;

        // Assert
        Assert.Equal(WorkItemStatus.Failed, detail.Run.Status);
        Assert.StartsWith("Subagent 'root/first'", detail.Run.Message);
        Assert.Equal(AgentRunCallStatus.Failed, detail.Tree!.Children[0].Status);
        Assert.Equal(AgentRunCallStatus.Completed, Assert.Single(detail.Tree.Children[0].Calls).Status);
        Assert.Equal(AgentRunCallStatus.NotCalled, detail.Tree.Children[1].Status);
    }

    private static (AgentUnitHost Test, AgentFeedResource Feed) Host()
    {
        var feed = new AgentFeedResource(Guid.NewGuid());
        return (new AgentUnitHost { Sources = new TestSources(Guid.NewGuid(), feed) }, feed);
    }

    private static async Task<Guid> StartTreeAsync(AgentUnitHost test, TayOsTestHost host, TayOsTestHost.OpenedUser user,
        AgentJobs jobs, AgentFeedResource feed)
    {
        var first = await SaveAsync(user, "First", [Tool(TestAgentTools.Feed, feed)]);
        var second = await SaveAsync(user, "Second", []);
        return await StartAsync(test, host, user, jobs, await SaveAsync(user, "Root", [], ("first", first), ("second", second)));
    }
}
