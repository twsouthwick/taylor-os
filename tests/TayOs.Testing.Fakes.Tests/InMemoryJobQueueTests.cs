using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class InMemoryJobQueueTests
{
    [Fact]
    public async Task ClaimSkipsCancelledWorkAndPicksTheOldestQueuedJob()
    {
        // Arrange
        var queue = new InMemoryJobQueue(new FakeTimeProvider());
        var cancelled = await queue.EnqueueAsync(new("first", "Test", "Skip me"), false, default);
        var request = new TabWorkRequest("second", "Test", "Run me");
        await queue.EnqueueAsync(request, true, default);
        await queue.EnqueueAsync(new("third", "Test", "Run later"), false, default);
        queue.Cancel(cancelled.Id);

        // Act
        var job = queue.Claim();

        // Assert
        Assert.NotNull(job);
        Assert.Equal(request, job.Request);
        Assert.True(job.Progress.ReplaySafe);
        Assert.Equal([WorkItemStatus.Cancelled, WorkItemStatus.Running, WorkItemStatus.Queued],
            queue.Jobs.Select(entry => entry.Progress.Status));
    }

    [Fact]
    public async Task FinishingAClaimedJobRecordsTheOutcomeAndTheCurrentTime()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var queue = new InMemoryJobQueue(time);
        var enqueued = await queue.EnqueueAsync(new("one", "Test", "Run me"), false, default);
        queue.Claim();
        time.Advance(TimeSpan.FromMinutes(1));

        // Act
        var finished = queue.Finish(enqueued.Id, WorkItemStatus.Completed, "Done");

        // Assert
        Assert.True(finished);
        var progress = Assert.Single(queue.Jobs).Progress;
        Assert.Equal((WorkItemStatus.Completed, "Done", 100, time.GetUtcNow()),
            (progress.Status, progress.Message, progress.PercentComplete, progress.UpdatedAt));
    }
}
