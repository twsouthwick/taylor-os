using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class SyntheticDashboardJobHandlerTests
{
    [Fact]
    public async Task DashboardAnalysisIsSyntheticAndReportsAResult()
    {
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = JobKind.AnalyzeDashboard };
        var queue = Substitute.For<IJobQueue>();
        queue.CheckpointAsync(job, 1, 90, Arg.Any<string>(), Arg.Any<JobResult>(), default).Returns(true);

        var outcome = await new SyntheticDashboardJobHandler().RunAsync(new("dashboard", "Analyze", null), new(job, queue), default);

        Assert.Equal(1, outcome.Result.SuccessfulSteps);
        Assert.Empty(outcome.Result.Recommendations);
        Assert.Equal("Reviewed sample workspace data", Assert.Single(outcome.Result.Summaries).Value);
    }
}
