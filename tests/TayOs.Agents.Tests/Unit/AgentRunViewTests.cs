using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Agents;
using TayOs.Models;
using TayOs.Plugins;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentRunViewTests
{
    private static readonly JobKind Workflow = new("TestWorkflow");

    [Theory]
    [InlineData("run", true)]
    [InlineData("workflow", true)]
    [InlineData("review", false)]
    [InlineData("none", false)]
    public void OnlyAgentAndWorkflowRunsOpenInTheAgentsRunsView(string kind, bool opens)
    {
        // Arrange
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddAgentWorkflow(new(new("test.workflow", "1", "Test workflow", "Runs a module step.", "Do the step.", []),
            Workflow, "test", "Run test workflow", "test_entry_point", "Start from the test entry point."));
        // This project also compiles the module's source, so name the entry point's type.
#pragma warning disable CS0436
        AgentsModule.AddAgents(builder.TayOs);
#pragma warning restore CS0436
        using var services = builder.Services.BuildServiceProvider();
        var source = Assert.Single(services.GetServices<IWorkItemViewSource>());
        var id = Guid.NewGuid().ToString("D");
        var job = new WorkItemProgress(id, "agents", "Run", WorkItemStatus.Failed, 0, "Failed.", DateTimeOffset.UnixEpoch, [], [],
            kind switch
            {
                "run" => AgentJobKinds.Run,
                "workflow" => Workflow,
                "review" => AgentJobKinds.ReviewDefinition,
                _ => default
            });

        // Act
        var view = source.Find(job);

        // Assert
        Assert.Equal(opens ? new WorkItemView("View run", "Agents", "agents", "runs", id) : null, view);
    }
}
