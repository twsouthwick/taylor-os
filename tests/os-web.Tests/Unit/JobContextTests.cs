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
        var job = _job with { Kind = MailJobKinds.SyncInbox, Attempts = 3, ConnectionAlias = "work" };

        var context = TestUsers.Execution(job, _queue);

        Assert.Equal(new JobInfo(job.Id, job.ExecutionId, MailJobKinds.SyncInbox, 3, "work",
            new JobLease(job.OwnerId, job.Id, job.LeaseToken)), context.Job);
    }

    [Fact]
    public void UserFeaturesComeFromTheJobsOwner()
    {
        var accounts = Substitute.For<IUserAccounts>();
        var feed = Substitute.For<IFeedSource>();
        feed.Id.Returns(Guid.NewGuid());
        var user = TestUsers.Features(_job.OwnerId, accounts, [feed]);

        var context = TestUsers.Execution(_job, _queue, user: user);

        Assert.Same(user, context.User);
        Assert.Same(accounts, context.User.Accounts);
        Assert.Same(feed, Assert.Single(context.User.Feeds));
        Assert.Same(feed, context.User.Feed(feed.Id));
        Assert.Null(context.User.Feed(Guid.NewGuid()));
    }

    [Fact]
    public void AnotherOwnersUserCannotRunTheJob()
    {
        Assert.Throws<UnauthorizedAccessException>(() =>
            TestUsers.Execution(_job, _queue, user: TestUsers.Features(Guid.NewGuid())));
    }

    [Fact]
    public async Task ConnectionResolvesTheJobsAccountInTheOwnersScope()
    {
        var account = Substitute.For<IConnectedAccount>();
        var accounts = Substitute.For<IUserAccounts>();
        accounts.GetAsync("work", Arg.Any<CancellationToken>()).Returns(account);
        accounts.ResolveAsync("work", Arg.Any<CancellationToken>()).Returns((account, false));
        var context = TestUsers.Execution(_job with { ConnectionAlias = "work" }, _queue,
            user: TestUsers.Features(_job.OwnerId, accounts));

        Assert.Equal("work", context.Connection?.Alias);
        Assert.Same(account, await context.Connection!.GetAsync(default));
        Assert.Equal((account, false), await context.Connection.ResolveAsync(default));
        await accounts.DidNotReceive().GetAsync(Arg.Is<string>(alias => alias != "work"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MissingOrUnavailableConnectionResolvesToNoAccount()
    {
        var accounts = Substitute.For<IUserAccounts>();
        accounts.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IConnectedAccount?)null);
        accounts.ResolveAsync("retired", Arg.Any<CancellationToken>()).Returns(((IConnectedAccount?)null, true));
        var user = TestUsers.Features(_job.OwnerId, accounts);

        var missing = TestUsers.Execution(_job with { ConnectionAlias = "gone" }, _queue, user: user);
        var retired = TestUsers.Execution(_job with { ConnectionAlias = "retired" }, _queue, user: user);

        Assert.Null(await missing.Connection!.GetAsync(default));
        Assert.Equal((null, true), await retired.Connection!.ResolveAsync(default));
    }

    [Fact]
    public void KindsWithoutAConnectionHaveNone()
    {
        Assert.Null(TestUsers.Execution(_job with { ConnectionAlias = "work" }, _queue, connection: JobConnection.None).Connection);
        Assert.Null(TestUsers.Execution(_job with { ConnectionAlias = null }, _queue).Connection);
    }

    [Fact]
    public async Task ResumedExecutionAdvancesOnlyAfterPersistingWithItsOriginalLease()
    {
        var saved = Partial with { SuccessfulSteps = 2 };
        _queue.ReadResult(_job).Returns(Partial);
        _queue.CheckpointAsync(_job, 2, 75, "Saved second step.", saved, default).Returns(true);
        var execution = TestUsers.Execution(_job, _queue);

        Assert.Equal((_job.ExecutionId, _job.OwnerId, _job.Id, _job.LeaseToken),
            (execution.Job.ExecutionId, execution.Job.Lease.OwnerId, execution.Job.Lease.JobId, execution.Job.Lease.Token));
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
        var execution = TestUsers.Execution(_job, _queue);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            execution.ReportAsync(checkpoint, progress, "Invalid progress.", Partial, default));

        await _queue.DidNotReceiveWithAnyArgs().CheckpointAsync(default!, default, default, default!, default!, default);
    }

    [Fact]
    public async Task CancelledProgressDoesNotReachTheQueue()
    {
        var execution = TestUsers.Execution(_job, _queue);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            execution.ReportAsync(2, 75, "Cancelled.", Partial, cancellation.Token));

        await _queue.DidNotReceiveWithAnyArgs().CheckpointAsync(default!, default, default, default!, default!, default);
    }
}
