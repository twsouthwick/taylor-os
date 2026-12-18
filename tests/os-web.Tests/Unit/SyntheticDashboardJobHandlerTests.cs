using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class SyntheticDashboardJobHandlerTests
{
    [Theory]
    [InlineData(JobKind.BuildCleanupPreview)]
    [InlineData(JobKind.ApplyCleanupPlan)]
    public async Task CleanupJobsAreSyntheticAndReportAResult(JobKind kind)
    {
        var job = new JobSnapshot { Id = Guid.NewGuid(), Kind = kind };
        var queue = Substitute.For<IJobQueue>();
        queue.CheckpointAsync(job, 1, 90, Arg.Any<string>(), Arg.Any<JobResult>(), default).Returns(true);

        var outcome = await new SyntheticDashboardJobHandler().RunAsync(new("mail", "Review inbox", null), new(job, queue), default);

        Assert.Equal(1, outcome.Result.SuccessfulSteps);
        if (kind == JobKind.BuildCleanupPreview)
        {
            Assert.Contains("no provider was contacted", Assert.Single(outcome.Result.Recommendations).Description);
        }
        else
        {
            Assert.Empty(outcome.Result.Recommendations);
            Assert.Contains("no mailbox changes were made", Assert.Single(outcome.Result.Summaries).Value);
        }
    }
}
