using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Agents;
using TayOs.Models;
using TayOs.Plugins;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AgentRunViewTests
{
    [Fact]
    public void AgentAndWorkflowRunsOpenInAgentsAndOtherJobsDont()
    {
        var builder = Host.CreateApplicationBuilder();
        var workflow = new JobKind("TestWorkflow");
        builder.TayOs.AddAgentWorkflow(new(new("test.workflow", "1", "Test workflow", "Runs a module step.", "Do the step.", []),
            workflow, "test", "Run test workflow", "test_entry_point", "Start from the test entry point."));
        builder.TayOs.AddAgentRuns();
        using var services = builder.Services.BuildServiceProvider();
        var source = Assert.Single(services.GetServices<IWorkItemViewSource>());

        var id = Guid.NewGuid().ToString("D");
        var expected = new WorkItemView("View run", "Agents", "agents", "runs", id);
        Assert.Equal(expected, source.Find(Job(id, AgentJobKinds.Run)));
        Assert.Equal(expected, source.Find(Job(id, workflow)));
        Assert.Null(source.Find(Job(id, AgentJobKinds.ReviewDefinition)));
        Assert.Null(source.Find(Job(id, default)));
    }

    private static WorkItemProgress Job(string id, JobKind kind) =>
        new(id, "agents", "Run", WorkItemStatus.Failed, 0, "Failed.", DateTimeOffset.UnixEpoch, [], [], kind);
}
