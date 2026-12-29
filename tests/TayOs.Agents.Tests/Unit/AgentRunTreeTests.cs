using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Agents;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AgentRunTreeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ProgressUsesOnlyTheCheckpointAndHighlightsTheDeepestRunningCall()
    {
        var jobId = Guid.NewGuid();
        var job = new JobResult([], [], 0, 0).WithSection(AgentRunTurns.AttemptSection, new AgentRunAttempt(jobId, 2))
            .WithSection(AgentRunTurns.ProgressSection, new[]
            {
                Step("root", AgentRunStepStatus.Running),
                Step("root/first", AgentRunStepStatus.Running)
            })
            .WithSection(AgentRunTurns.StepsSection, new[]
            {
                new AgentRunStep(Step("root/first", AgentRunStepStatus.Completed), "1", [new("Private source")], "Private output")
            });
        var work = new WorkItemProgress("run", "agents", "Run agent", WorkItemStatus.Running, 0, "Running", Now, [], []);
        var checkpoint = Assert.IsType<AgentRunCheckpoint>(AgentRunTree.ProjectProgress(work, job).Detail);
        Assert.Equal((jobId, 2), (checkpoint.JobId, checkpoint.Attempt));
        var unmarked = new JobResult([], [], 0, 0).WithSection(AgentRunTurns.ProgressSection, checkpoint.Steps);
        Assert.Null(AgentRunTree.ProjectProgress(work, unmarked).Detail);
        Assert.Null(AgentRunTree.ProjectProgress(work with { Status = WorkItemStatus.Queued }, job).Detail);
        var tree = AgentRunTree.Build(Summary(WorkItemStatus.Running), Definition(), checkpoint.Steps, []);
        Assert.False(tree.Working);
        Assert.True(tree.Children[0].Working);
        Assert.Equal(AgentRunCallStatus.NotCalled, tree.Children[1].Status);
        var call = Assert.Single(tree.Children[0].Calls);
        Assert.Equal(1, call.SourceCount);
        Assert.Null(call.ToolCalls);
        Assert.Null(call.OutputExcerpt);
        Assert.Empty(call.Sources);
    }

    [Fact]
    public void FinalStepsKeepCallOrderAndCapOutputAndFailedRunsOnlyKeepMetadata()
    {
        var first = Step("root/first", AgentRunStepStatus.Completed);
        var second = first with { StartedAt = Now.AddSeconds(1) };
        AgentRunStep[] steps = [new(first, "1", [new("Fixture source")], new string('a', 501)), new(second, "1", [], "Second")];
        var completed = AgentRunTree.Build(Summary(WorkItemStatus.Completed), Definition(), [], steps);
        Assert.Collection(completed.Children[0].Calls,
            call =>
            {
                Assert.Equal(first.StartedAt, call.StartedAt);
                Assert.Equal("Fixture source", Assert.Single(call.Sources).Label);
                Assert.Equal(500, call.OutputExcerpt!.Length);
                Assert.Equal(2, call.ToolCalls);
            },
            call => Assert.Equal("Second", call.OutputExcerpt));

        var failure = second with { Status = AgentRunStepStatus.Failed };
        var failed = AgentRunTree.Build(Summary(WorkItemStatus.Failed), Definition(), [first, failure], steps);
        Assert.Equal(AgentRunCallStatus.Failed, failed.Children[0].Status);
        Assert.All(failed.Children[0].Calls, call =>
        {
            Assert.Empty(call.Sources);
            Assert.Null(call.OutputExcerpt);
            Assert.Null(call.ToolCalls);
        });
    }

    [Fact]
    public void ASingleNodeRunWithoutProgressDoesNotReportZeroSources()
    {
        var root = AgentRunTree.Build(Summary(WorkItemStatus.Failed), new("root", "1", "Answer.", []) { PrivateTitle = "Root" }, [], []);
        Assert.Null(Assert.Single(root.Calls).SourceCount);
    }

    [Fact]
    public void AFinalAccessFailureMarksTheNamedNodeWithoutChangingItsCompletedCall()
    {
        var call = Step("root/first", AgentRunStepStatus.Completed);
        var run = Summary(WorkItemStatus.Failed) with { Message = "Subagent 'root/first' could not use an approved source." };
        var tree = AgentRunTree.Build(run, Definition(), [call], [], "agent_subagent_access");
        Assert.Equal(AgentRunCallStatus.Failed, tree.Children[0].Status);
        Assert.Equal(AgentRunCallStatus.Completed, Assert.Single(tree.Children[0].Calls).Status);
        Assert.Equal(AgentRunCallStatus.NotCalled, tree.Children[1].Status);
    }

    private static AgentRunStepProgress Step(string path, AgentRunStepStatus status) => new(path, "Agent", status,
        Now, status == AgentRunStepStatus.Running ? null : Now.AddSeconds(2), ToolCalls: 2, SourcesRead: 1);

    private static AgentRunSummary Summary(WorkItemStatus status) => new(Guid.NewGuid(), "Root", "1", "Manual", status,
        Now, Now, Now.AddSeconds(2), status == WorkItemStatus.Running ? null : Now.AddSeconds(2), false, "Fixture");

    private static AgentDefinitionSnapshot Definition() => new("root", "1", "Delegate.", [])
    {
        PrivateTitle = "Root",
        Subagents = [new("first", "Read", new("first", "1", "Read.", []) { BuiltInTitle = "First" }),
            new("second", "Read", new("second", "1", "Read.", []) { BuiltInTitle = "Second" })]
    };
}
