using NSubstitute;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class JobContextTests
{
    private readonly IJobLeaseStore _queue = Substitute.For<IJobLeaseStore>();
    private readonly JobSnapshot _job = new()
    {
        OwnerId = Guid.NewGuid(), Id = Guid.NewGuid(), LeaseToken = Guid.NewGuid(), ExecutionId = Guid.NewGuid(),
        Checkpoint = 1, Progress = 50, Result = "saved"
    };
    private static readonly JobResult Partial = new([new("sample", "Read", "Read sample")], [], 1, 0);

    [Fact]
    public void JobExposesTheClaimedAttempt()
    {
        // Arrange
        var job = _job with { Kind = MailJobKinds.SyncInbox, Attempts = 3, ConnectionAlias = "work" };

        // Act
        var context = TestUsers.Execution(job, _queue);

        // Assert
        Assert.Equal(new JobInfo(job.Id, job.ExecutionId, MailJobKinds.SyncInbox, 3, "work",
            new JobLease(job.OwnerId, job.Id, job.LeaseToken)), context.Job);
    }

    [Fact]
    public void UserFeaturesComeFromTheJobsOwner()
    {
        // Arrange
        var account = Substitute.For<IConnectedAccount>();
        account.Alias.Returns("work");
        var feed = Substitute.For<IFeedSource>();
        feed.Id.Returns(Guid.NewGuid());
        var user = TestUsers.Features(_job.OwnerId, [account], [feed]);

        // Act
        var context = TestUsers.Execution(_job, _queue, user: user);

        // Assert
        Assert.Same(user, context.User);
        Assert.Same(account, Assert.Single(context.User.Accounts));
        Assert.Same(feed, Assert.Single(context.User.Feeds));
        Assert.Same(feed, context.User.Feed(feed.Id));
        Assert.Null(context.User.Feed(Guid.NewGuid()));
    }

    [Fact]
    public void AnotherOwnersUserCannotRunTheJob()
    {
        // Arrange
        var otherUser = TestUsers.Features(Guid.NewGuid());

        // Act & Assert
        Assert.Throws<UnauthorizedAccessException>(() => TestUsers.Execution(_job, _queue, user: otherUser));
    }

    [Fact]
    public async Task ConnectionResolvesTheJobsAccountInTheOwnersScope()
    {
        // Arrange
        var account = Substitute.For<IConnectedAccount>();
        account.Alias.Returns("work");
        var context = TestUsers.Execution(_job with { ConnectionAlias = "work" }, _queue,
            user: TestUsers.Features(_job.OwnerId, [account]));

        // Act
        var resolved = await context.Connection!.ResolveAsync(default);

        // Assert
        Assert.Equal("work", context.Connection.Alias);
        Assert.Equal((account, false), resolved);
    }

    [Theory]
    [InlineData("gone", false)]
    [InlineData("retired", true)]
    public async Task MissingOrUnavailableConnectionResolvesToNoAccount(string alias, bool providerUnavailable)
    {
        // Arrange
        var user = TestUsers.Features(_job.OwnerId);
        user.Features.AddKeyed("retired", new AccountProviderUnavailable("retired", "retired", "Retired", default));
        var context = TestUsers.Execution(_job with { ConnectionAlias = alias }, _queue, user: user);

        // Act
        var resolved = await context.Connection!.ResolveAsync(default);

        // Assert
        Assert.Equal((null, providerUnavailable), resolved);
    }

    [Theory]
    [InlineData("work", true)]
    [InlineData("gone", false)]
    public async Task GettingTheConnectionReturnsOnlyTheJobsBoundAccount(string alias, bool found)
    {
        // Arrange
        var account = Substitute.For<IConnectedAccount>();
        account.Alias.Returns("work");
        var context = TestUsers.Execution(_job with { ConnectionAlias = alias }, _queue,
            user: TestUsers.Features(_job.OwnerId, [account]));

        // Act
        var connected = await context.Connection!.GetAsync(default);

        // Assert
        Assert.Same(found ? account : null, connected);
    }

    [Theory]
    [InlineData("work", JobConnection.None)]
    [InlineData(null, JobConnection.Required)]
    public void KindsWithoutAConnectionHaveNone(string? alias, JobConnection connection)
    {
        // Arrange
        var job = _job with { ConnectionAlias = alias };

        // Act
        var context = TestUsers.Execution(job, _queue, connection: connection);

        // Assert
        Assert.Null(context.Connection);
    }

    [Fact]
    public void AResumedExecutionStartsFromItsSavedCheckpointWithItsOriginalLease()
    {
        // Arrange
        _queue.ReadResult(_job).Returns(Partial);

        // Act
        var execution = TestUsers.Execution(_job, _queue);

        // Assert
        Assert.Equal((_job.ExecutionId, _job.OwnerId, _job.Id, _job.LeaseToken),
            (execution.Job.ExecutionId, execution.Job.Lease.OwnerId, execution.Job.Lease.JobId, execution.Job.Lease.Token));
        Assert.Equal((1, 50, Partial), (execution.Checkpoint, execution.Progress, execution.PartialResult));
    }

    [Fact]
    public async Task ResumedExecutionAdvancesOnlyAfterPersistingWithItsOriginalLease()
    {
        // Arrange
        var saved = Partial with { SuccessfulSteps = 2 };
        _queue.ReadResult(_job).Returns(Partial);
        _queue.CheckpointAsync(_job, 2, 75, "Saved second step.", saved, default).Returns(true);
        var execution = TestUsers.Execution(_job, _queue);

        // Act
        await execution.ReportAsync(2, 75, "Saved second step.", saved, default);

        // Assert
        Assert.Equal((2, 75), (execution.Checkpoint, execution.Progress));
    }

    [Fact]
    public async Task ProgressThatCantBePersistedWithTheLeaseCancelsAndKeepsTheLastCheckpoint()
    {
        // Arrange
        var saved = Partial with { SuccessfulSteps = 2 };
        _queue.ReadResult(_job).Returns(Partial);
        _queue.CheckpointAsync(_job, 2, 75, "Saved second step.", saved, default).Returns(true);
        var execution = TestUsers.Execution(_job, _queue);
        await execution.ReportAsync(2, 75, "Saved second step.", saved, default);

        // Act
        var error = await Record.ExceptionAsync(() => execution.ReportAsync(3, 90, "Lease lost.", saved, default));

        // Assert
        Assert.IsType<OperationCanceledException>(error);
        Assert.Equal((2, 75), (execution.Checkpoint, execution.Progress));
    }

    [Theory]
    [InlineData(1, 75)]
    [InlineData(2, 49)]
    [InlineData(2, 100)]
    public async Task InvalidProgressDoesNotReachTheQueue(int checkpoint, int progress)
    {
        // Arrange
        var execution = TestUsers.Execution(_job, _queue);

        // Act
        var error = await Record.ExceptionAsync(() =>
            execution.ReportAsync(checkpoint, progress, "Invalid progress.", Partial, default));

        // Assert
        Assert.IsType<ArgumentOutOfRangeException>(error);
        await _queue.DidNotReceiveWithAnyArgs().CheckpointAsync(default!, default, default, default!, default!, default);
    }

    [Fact]
    public async Task CancelledProgressDoesNotReachTheQueue()
    {
        // Arrange
        var execution = TestUsers.Execution(_job, _queue);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        // Act
        var error = await Record.ExceptionAsync(() =>
            execution.ReportAsync(2, 75, "Cancelled.", Partial, cancellation.Token));

        // Assert
        Assert.IsType<OperationCanceledException>(error);
        await _queue.DidNotReceiveWithAnyArgs().CheckpointAsync(default!, default, default, default!, default!, default);
    }
}
