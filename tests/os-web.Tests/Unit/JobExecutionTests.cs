using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class JobExecutionTests
{
    private readonly IJobLeaseStore _queue = Substitute.For<IJobLeaseStore>();
    private readonly JobSnapshot _job = new()
    {
        OwnerId = Guid.NewGuid(), Id = Guid.NewGuid(), LeaseToken = Guid.NewGuid(), ExecutionId = Guid.NewGuid(),
        Checkpoint = 1, Progress = 50, Result = "saved"
    };
    private static readonly JobResult Partial = new([new("sample", "Read", "Read sample")], [], 1, 0);

    [Fact]
    public void UserRequiresAClaimForTheSnapshotOwner()
    {
        var user = TestUsers.Identity(_job.OwnerId);
        var claimed = _job with { ExecutionUser = user };

        Assert.Same(user, new WorkerJobExecution(claimed, _queue).User);
        Assert.Throws<UnauthorizedAccessException>(() => new WorkerJobExecution(_job, _queue).User);
        Assert.Throws<UnauthorizedAccessException>(() => new WorkerJobExecution(claimed with { OwnerId = Guid.NewGuid() }, _queue).User);
    }

    [Fact]
    public async Task ResumedExecutionAdvancesOnlyAfterPersistingWithItsOriginalLease()
    {
        var saved = Partial with { SuccessfulSteps = 2 };
        _queue.ReadResult(_job).Returns(Partial);
        _queue.CheckpointAsync(_job, 2, 75, "Saved second step.", saved, default).Returns(true);
        var execution = new WorkerJobExecution(_job, _queue);

        Assert.Equal((_job.ExecutionId, _job.OwnerId, _job.Id, _job.LeaseToken),
            (execution.ExecutionId, execution.Lease.OwnerId, execution.Lease.JobId, execution.Lease.Token));
        Assert.Equal((1, 50, Partial), (execution.Checkpoint, execution.Progress, execution.PartialResult));

        await execution.ReportAsync(2, 75, "Saved second step.", saved, default);
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            execution.ReportAsync(3, 90, "Lease lost.", saved, default));
        Assert.Equal((2, 75), (execution.Checkpoint, execution.Progress));
    }

    [Theory]
    [InlineData(1, 75)]
    [InlineData(2, 49)]
    [InlineData(2, 100)]
    public async Task InvalidProgressDoesNotReachTheQueue(int checkpoint, int progress)
    {
        var execution = new WorkerJobExecution(_job, _queue);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            execution.ReportAsync(checkpoint, progress, "Invalid progress.", Partial, default));

        await _queue.DidNotReceiveWithAnyArgs().CheckpointAsync(default!, default, default, default!, default!, default);
    }

    [Fact]
    public async Task CancelledProgressDoesNotReachTheQueue()
    {
        var execution = new WorkerJobExecution(_job, _queue);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            execution.ReportAsync(2, 75, "Cancelled.", Partial, cancellation.Token));

        await _queue.DidNotReceiveWithAnyArgs().CheckpointAsync(default!, default, default, default!, default!, default);
    }
}
