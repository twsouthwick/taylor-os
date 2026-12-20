using System.Text.Json;
using TayOs.Models;
using TayOs.Services.AgentRuns;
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

    private static TabWorkRequest Request(AgentRunInput input) =>
        new("request", "agents", "Run agent", Detail: JsonSerializer.Serialize(input));
}
