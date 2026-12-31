using NSubstitute;
using TayOs.Cards;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class SyntheticDashboardJobHandlerTests
{
    [Fact]
    public async Task DashboardAnalysisIsSyntheticAndReportsAResult()
    {
        // Arrange
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = JobKind.AnalyzeDashboard };
        var queue = Substitute.For<IJobLeaseStore>();
        queue.CheckpointAsync(job, 1, 90, Arg.Any<string>(), Arg.Any<JobResult>(), default).Returns(true);

        // Act
        var outcome = await new SyntheticDashboardJobHandler().RunAsync(new("dashboard", "Analyze", null), TestUsers.Execution(job, queue), default);

        // Assert
        Assert.Equal(1, outcome.Result.SuccessfulSteps);
        Assert.Empty(outcome.Result.Recommendations);
        Assert.Equal("Reviewed sample workspace data", Assert.Single(outcome.Result.Summaries).Value);
    }

    [Fact]
    public async Task SampleClassificationBuildsCardsWithItsListFallbacks()
    {
        // Arrange
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Kind = MailJobKinds.ClassifyMessages };
        var queue = Substitute.For<IJobLeaseStore>();
        queue.CheckpointAsync(job, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<JobResult>(), default).Returns(true);

        // Act
        var outcome = await new TestSampleMailJobHandler().RunAsync(new("mail", "Classify", null), TestUsers.Execution(job, queue), default);

        // Assert
        var recommendation = Assert.Single(outcome.Result.Recommendations);
        Assert.Equal("Review sample follow-up", recommendation.Title);
        Assert.Equal(2, outcome.Result.Summaries.Count);
        Assert.All([outcome.Result.CardJson, recommendation.CardJson],
            json => Assert.IsType<CardParseResult.Success>(CardParser.Parse(json!)));
    }
}
