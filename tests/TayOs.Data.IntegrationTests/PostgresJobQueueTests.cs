using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class PostgresJobQueueTests(PostgresFixture postgres)
{
    // Rows are stamped with a fixed instant, so no assertion depends on the wall clock.
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task EnqueuePublishesOnlyAfterTheJobIsVisibleToAnotherConnection()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var found = false;
        var watch = test.Changes.Watch(test.OwnerId, ChangeTopic.Jobs);
        using var registration = watch.RegisterChangeCallback(_ =>
        {
            using var db = test.Factory.CreateDbContext();
            db.SetOwner(test.OwnerId);
            found = db.Jobs.Any(job => job.OwnerId == test.OwnerId);
        }, null);

        // Act
        await test.Queue.EnqueueAsync(ClassifyRequest, replaySafe: true, default);

        // Assert
        Assert.True(watch.HasChanged);
        Assert.True(found);
    }

    [PostgresFact]
    public async Task AReplayedEnqueueReturnsTheSameJobWithoutPublishing()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var job = await test.Queue.EnqueueAsync(ClassifyRequest, replaySafe: true, default);
        var watch = test.Changes.Watch(test.OwnerId, ChangeTopic.Jobs);

        // Act
        var replayed = await test.Queue.EnqueueAsync(ClassifyRequest, replaySafe: true, default);

        // Assert
        Assert.Equal(job.Id, replayed.Id);
        Assert.False(watch.HasChanged);
    }

    [PostgresTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CompetingClaimsRespectGlobalCapacityAndLaneOrder(int capacity)
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var first = await test.EnqueueAsync("first", "personal");
        await test.EnqueueAsync("second", "personal");
        var otherLane = await test.EnqueueAsync("calendar", "workiq");
        var jobs = test.CreateSystemJobs(capacity);

        // Act
        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => jobs.ClaimAsync(default)));

        // Assert
        var claimed = claims.OfType<JobSnapshot>().ToArray();
        Assert.Equal(capacity, claimed.Length);
        var claim = Assert.Single(claimed, job => job.Id == first.Id);
        Assert.Equal(test.OwnerId, first.OwnerId);
        Assert.Equal((first.Id, 1, test.OwnerId), (claim.Id, claim.Attempts, claim.OwnerId));
        if (capacity == 2)
        {
            Assert.Contains(claimed, job => job.Id == otherLane.Id);
        }
    }

    [PostgresFact]
    public async Task MessagesDigestRequestsShareOneActiveJobOnTheirOwnLane()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var queue = test.Queue;
        var systemJobs = test.CreateSystemJobs(3);
        var mail = await test.EnqueueAsync("Classify", "personal");
        var first = await queue.EnqueueAsync(Digest("first"), replaySafe: true, default);
        var second = await queue.EnqueueAsync(Digest("second"), replaySafe: true, default);
        var repeated = await queue.EnqueueAsync(Digest("second"), replaySafe: true, default);
        var otherOwner = await test.QueueFor(test.OtherOwnerId).EnqueueAsync(Digest("other owner"), replaySafe: true, default);

        // Act
        var claims = new[] { await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default) };

        // Assert
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Id, repeated.Id);
        Assert.NotEqual(first.Id, otherOwner.Id);
        Assert.Null(first.ConnectionAlias);
        // The digest's lane doesn't wait behind mailbox jobs.
        Assert.Equal(new[] { mail.Id, first.Id, otherOwner.Id }.Order(), claims.Select(claim => claim!.Id).Order());
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADigestRequestStartsANewJobOnlyAfterTheActiveDigestFinishes(bool finish)
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var first = await test.Queue.EnqueueAsync(Digest("first"), replaySafe: true, default);
        var digest = await test.SystemJobs.ClaimAsync(default) ?? throw new InvalidOperationException("No digest was claimed.");
        var finished = finish
            ? await test.SystemJobs.FinishAsync(digest, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default)
            : (bool?)null;

        // Act
        var next = await test.Queue.EnqueueAsync(Digest("next"), replaySafe: true, default);

        // Assert
        Assert.Equal(first.Id, digest.Id);
        if (finish)
        {
            Assert.True(finished);
            Assert.NotEqual(first.Id, next.Id);
        }
        else
        {
            Assert.Equal(first.Id, next.Id);
        }
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerWideJobsCannotNameAConnection(bool module)
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var queue = test.QueueFor(test.OwnerId, ModuleRegistrations());
        var request = module
            ? new TabWorkRequest("module", "module", "Module digest", "synthetic", Kind: TestModuleJobHandler.Kind)
            : Digest("with a connection");

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(request with { ConnectionAlias = "personal" }, replaySafe: true, default));
    }

    [PostgresFact]
    public async Task AModuleKindIsStoredByNameAndAdmittedByItsRegistration()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var refresh = new JobKind("Module.Refresh-1");
        var unregistered = new JobKind("module_other");
        JobRegistration[] registrations =
        [
            .. TestJobRegistrations.Platform,
            TestJobRegistrations.Rule(refresh) with { Lane = ":module", Coalescing = JobCoalescing.SameKindAndConnection },
        ];
        var queue = test.QueueFor(test.OwnerId, registrations);
        var systemJobs = test.CreateSystemJobs(3);
        var mail = await test.EnqueueAsync("Classify", "personal");
        var first = await queue.EnqueueAsync(Request("first", "personal"), replaySafe: true, default);
        var sameConnection = await queue.EnqueueAsync(Request("second", "personal"), replaySafe: true, default);
        var otherConnection = await queue.EnqueueAsync(Request("third", "workiq"), replaySafe: true, default);
        var other = await queue.EnqueueAsync(Request("other", "personal") with { Kind = unregistered }, replaySafe: true, default);

        // Act
        var claims = new[] { await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default) };

        // Assert
        Assert.Equal(first.Id, sameConnection.Id);
        Assert.NotEqual(first.Id, otherConnection.Id);
        Assert.Equal(refresh, (await queue.GetAsync(first.Id, default))!.Kind);
        Assert.Equal(unregistered, (await queue.GetAsync(other.Id, default))!.Kind);
        await using (var db = test.Factory.CreateDbContext())
        {
            var lanes = await db.Jobs.IgnoreQueryFilters().Where(job => job.OwnerId == test.OwnerId)
                .ToDictionaryAsync(job => job.Id, job => (job.Lane, job.Kind.Name));
            Assert.Equal((":module", "Module.Refresh-1"), lanes[first.Id]);
            Assert.Equal((":module", "Module.Refresh-1"), lanes[otherConnection.Id]);
            // An unregistered kind runs on its connection's lane, without coalescing.
            Assert.Equal(("personal", "module_other"), lanes[other.Id]);
        }
        // The registered lane doesn't wait behind the connection's jobs, and runs its own jobs in order.
        Assert.Equal(new[] { mail.Id, first.Id }.Order(), claims.OfType<JobSnapshot>().Select(claim => claim.Id).Order());

        TabWorkRequest Request(string id, string alias) => new(id, "module", "Refresh", Kind: refresh, ConnectionAlias: alias);
    }

    [PostgresFact]
    public async Task AModuleQueuesOwnerWideJobsWithThePayloadItBuilds()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var queue = test.QueueFor(test.OwnerId, ModuleRegistrations());
        var request = new TabWorkRequest("module", "module", "Module digest", "synthetic", Kind: TestModuleJobHandler.Kind);

        // Act
        var job = await queue.EnqueueAsync(request, replaySafe: true, default);

        // Assert
        var saved = (await queue.GetAsync(job.Id, default))!;
        Assert.Equal((TestModuleJobHandler.Kind, null), (saved.Kind, saved.ConnectionAlias));
        Assert.Equal(new TestModulePayload("module", "Module digest", "Note: synthetic"), JsonSerializer.Deserialize<TestModulePayload>(saved.Payload));
        await using var db = test.Factory.CreateDbContext();
        Assert.Equal(":test-module", (await db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == job.Id)).Lane);
    }

    [PostgresFact]
    public async Task DashboardListOrdersActiveJobsThenCapsRecentTerminalJobsForTheOwner()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var running = await test.EnqueueAsync("first", "personal");
        var claim = await test.SystemJobs.ClaimAsync(default);
        var queued = await test.EnqueueAsync("second", "personal");
        var otherQueued = await test.QueueFor(test.OtherOwnerId).EnqueueAsync(
            new TabWorkRequest("other", "dashboard", "Other owner", Kind: JobKind.AnalyzeDashboard), replaySafe: true, default);
        var time = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        var terminal = Enumerable.Range(0, 51).Select(index => TerminalJob(index)).ToArray();
        await SaveJobsAsync(test, test.OwnerId, terminal);
        await SaveJobsAsync(test, test.OtherOwnerId, [TerminalJob(51)]);

        // Act
        var listed = await test.Queue.ListAsync(default);

        // Assert
        Assert.Equal(running.Id, claim?.Id);
        Assert.Equal([running.Id, queued.Id, .. terminal.Skip(1).Reverse().Select(job => job.Id)], listed.Select(job => job.Id));
        Assert.Equal(await test.Queue.GetAsync(running.Id, default), listed[0]);
        Assert.DoesNotContain(listed, job => job.Id == otherQueued.Id);

        Job TerminalJob(int index) => new()
        {
            Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), IdempotencyKey = $"terminal:{index}",
            Kind = JobKind.AnalyzeDashboard, Lane = ":test", Status = WorkItemStatus.Completed,
            Payload = "{}", CreatedAt = time, AvailableAt = time, UpdatedAt = time.AddMinutes(index),
        };
    }

    [PostgresFact]
    public async Task LatestTerminalStatusesAreScopedToEachSourceEvenAfterUnrelatedJobs()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var sync = CalendarJobKinds.SyncCalendar;
        var digest = NewsJobKinds.DigestNews;
        await SaveJobsAsync(test, test.OwnerId,
            [SourceJob(sync, "personal", WorkItemStatus.Failed), SourceJob(sync, "workiq", WorkItemStatus.Completed),
                SourceJob(digest, null, WorkItemStatus.Failed)]);
        await SaveJobsAsync(test, test.OtherOwnerId,
            [SourceJob(sync, "personal", WorkItemStatus.Completed), SourceJob(digest, null, WorkItemStatus.Completed)]);
        await SaveJobsAsync(test, test.OwnerId,
            [.. Enumerable.Range(0, 51).Select(_ => SourceJob(JobKind.AnalyzeDashboard, null, WorkItemStatus.Completed, hoursLater: 1)),
                SourceJob(sync, "personal", WorkItemStatus.Queued, hoursLater: 1), SourceJob(digest, null, WorkItemStatus.Running, hoursLater: 1)]);

        // Act
        var (syncStatuses, digestStatuses) = (await test.Queue.ReadLatestTerminalStatusesAsync(sync, default),
            await test.Queue.ReadLatestTerminalStatusesAsync(digest, default));

        // Assert
        Assert.DoesNotContain(await test.Queue.ListAsync(default), job => job.Status == WorkItemStatus.Failed);
        Assert.Equal([new("personal", WorkItemStatus.Failed), new("workiq", WorkItemStatus.Completed)],
            syncStatuses.OrderBy(status => status.ConnectionAlias));
        Assert.Equal(new(null, WorkItemStatus.Failed), Assert.Single(digestStatuses));
    }

    [PostgresFact]
    public async Task ALaterTerminalJobReplacesItsSourcesLatestStatus()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var digest = NewsJobKinds.DigestNews;
        await SaveJobsAsync(test, test.OwnerId, [SourceJob(digest, null, WorkItemStatus.Failed)]);
        await SaveJobsAsync(test, test.OwnerId, [SourceJob(digest, null, WorkItemStatus.Running, hoursLater: 1)]);
        await SaveJobsAsync(test, test.OwnerId, [SourceJob(digest, null, WorkItemStatus.Completed, hoursLater: 1)]);

        // Act
        var statuses = await test.Queue.ReadLatestTerminalStatusesAsync(digest, default);

        // Assert
        Assert.Equal(new(null, WorkItemStatus.Completed), Assert.Single(statuses));
    }

    [PostgresFact]
    public async Task ReadLatestReturnsTheOwnersNewestJobOfASourceWithTheRequestedStatus()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var digest = NewsJobKinds.DigestNews;
        var completed = SourceJob(digest, null, WorkItemStatus.Completed);
        var failed = SourceJob(digest, null, WorkItemStatus.Failed);
        await SaveJobsAsync(test, test.OwnerId, [completed]);
        await SaveJobsAsync(test, test.OwnerId, [failed]);
        await SaveJobsAsync(test, test.OtherOwnerId, [SourceJob(digest, null, WorkItemStatus.Completed)]);

        // Act
        var (any, latestCompleted, latestCancelled) = (await test.Queue.ReadLatestAsync(digest, null, default),
            await test.Queue.ReadLatestAsync(digest, WorkItemStatus.Completed, default),
            await test.Queue.ReadLatestAsync(digest, WorkItemStatus.Cancelled, default));

        // Assert
        Assert.Equal(failed.Id, any?.Id);
        Assert.Equal(completed.Id, latestCompleted?.Id);
        Assert.Null(latestCancelled);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryingAFailedDigestWhileAnotherIsActiveIsAcknowledgedAsThatJob(bool activeFinished)
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var systemJobs = test.CreateSystemJobs(3);
        var (failed, active, firstClaim, failedFinished) = await FailADigestThenStartAnotherAsync(test);
        var firstRetry = await test.Queue.RetryAsync(failed.Id, default);
        Guid? activeClaim = null;
        bool? finishedActive = null;
        if (activeFinished)
        {
            var running = await systemJobs.ClaimAsync(default) ?? throw new InvalidOperationException("No active digest was claimed.");
            activeClaim = running.Id;
            finishedActive = await systemJobs.FinishAsync(running, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default);
        }

        // Act
        var retry = await test.Queue.RetryAsync(failed.Id, default);

        // Assert
        Assert.Equal(failed.Id, firstClaim);
        Assert.True(failedFinished);
        Assert.Equal(active.Id, firstRetry?.Id);
        if (activeFinished)
        {
            Assert.Equal(active.Id, activeClaim);
            Assert.True(finishedActive);
        }
        // Once nothing is active, the same retry key still returns that job rather than starting another.
        Assert.Equal(active.Id, retry?.Id);
    }

    [PostgresFact]
    public async Task LockedLaneHeadIsSkippedWithoutOvertakingIt()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var head = await test.EnqueueAsync("head", "personal");
        await test.EnqueueAsync("behind head", "personal");
        var otherLane = await test.EnqueueAsync("different lane", "workiq");
        await using var db = test.Factory.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM jobs.jobs WHERE "Id" = {head.Id} FOR UPDATE""");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // Act
        var claim = await test.SystemJobs.ClaimAsync(timeout.Token);

        // Assert
        Assert.Equal(otherLane.Id, claim?.Id);
    }

    [PostgresFact]
    public async Task SameAliasAcrossOwnersRunsInSeparateLanesButJobKindsShareAnOwnersLane()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var systemJobs = test.CreateSystemJobs(3);
        var head = await test.EnqueueAsync("Classify", "personal");
        await test.EnqueueAsync("Sync", "personal", MailJobKinds.SyncInbox);
        var otherOwner = await test.QueueFor(test.OtherOwnerId).EnqueueAsync(new TabWorkRequest("sync", "mail", "Sync", Kind: MailJobKinds.SyncInbox, ConnectionAlias: "personal"), replaySafe: true, default);

        // Act
        var claims = new[] { await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default) };

        // Assert
        Assert.Equal([head.Id, otherOwner.Id, null], claims.Select(claim => claim?.Id));
    }

    [PostgresFact]
    public async Task ALanesNextJobRunsOnceItsHeadFinishes()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var systemJobs = test.CreateSystemJobs(3);
        var first = await test.EnqueueAsync("Classify", "personal");
        var next = await test.EnqueueAsync("Sync", "personal", MailJobKinds.SyncInbox);
        var head = await systemJobs.ClaimAsync(default) ?? throw new InvalidOperationException("No lane head was claimed.");
        var finished = await systemJobs.FinishAsync(head, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default);

        // Act
        var claim = await systemJobs.ClaimAsync(default);

        // Assert
        Assert.Equal(first.Id, head.Id);
        Assert.True(finished);
        Assert.Equal(next.Id, claim?.Id);
    }

    [PostgresFact]
    public async Task QueuePersistsOnlyTheHandlerPayloadNotTheFullRequest()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var request = new TabWorkRequest("preview", "mail", "Review inbox", "Synthetic description",
            Detail: "UI-only detail", Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: "personal");

        // Act
        var item = await test.Queue.EnqueueAsync(request, replaySafe: true, default);

        // Assert
        var job = Assert.IsType<JobSnapshot>(await test.Queue.GetAsync(item.Id, default));
        using var document = JsonDocument.Parse(job.Payload);
        Assert.Equal(new[] { "Description", "Source", "Title" },
            document.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(new DashboardJobPayload("mail", "Review inbox", "Synthetic description"),
            document.RootElement.Deserialize<DashboardJobPayload>());
    }

    [PostgresFact]
    public async Task ExpiredUnsafeJobRequiresReconciliationAndIsNotReplayed()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var original = await test.Queue.EnqueueAsync(new TabWorkRequest("unsafe", "mail", "Unsafe synthetic job"),
            replaySafe: false, default);
        var beforeExpiry = await test.SystemJobs.ClaimAsync(default);
        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, original.Id);

        // Act
        var recovered = await test.SystemJobs.ClaimAsync(default);

        // Assert
        Assert.Equal(original.Id, beforeExpiry?.Id);
        var failed = Assert.IsType<JobSnapshot>(recovered);
        Assert.Equal((original.Id, WorkItemStatus.Failed, 1), (failed.Id, failed.Status, failed.Attempts));
        Assert.Contains("Reconcile", failed.Message);
        Assert.Null(await test.Queue.RetryAsync(original.Id, default));
    }

    [PostgresFact]
    public async Task RecoveryHonorsCancellationPersistedBeforeTheWorkerStopped()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.EnqueueAsync("cancel before recovery", "personal");
        var claimed = await test.SystemJobs.ClaimAsync(default) ?? throw new InvalidOperationException("No job was claimed.");
        var checkpointed = await test.SystemJobs.CheckpointAsync(claimed, 1, 50, "Saved partial progress.", Partial, default);
        var cancellationAccepted = await test.Queue.CancelAsync(item.Id, default);
        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, claimed.Id);

        // Act
        var recovered = await test.SystemJobs.ClaimAsync(default);

        // Assert
        Assert.True(checkpointed);
        Assert.True(cancellationAccepted);
        var cancelled = Assert.IsType<JobSnapshot>(recovered);
        Assert.Equal((WorkItemStatus.Cancelled, 1), (cancelled.Status, cancelled.Attempts));
        Assert.Equal(1, test.Queue.ReadResult(cancelled)!.SuccessfulSteps);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReplacementLeaseOnlyResumesTheCheckpointAfterExpiry(bool expired)
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var old = await ClaimACheckpointedJobAsync(test);
        if (expired)
        {
            await using var db = test.Factory.CreateDbContext();
            await ExpireAsync(db, old.Id);
        }
        var replacement = test.CreateSystemJobs(1);

        // Act
        var resumed = await replacement.ClaimAsync(default);

        // Assert
        if (!expired)
        {
            Assert.Null(resumed);
            return;
        }
        var job = Assert.IsType<JobSnapshot>(resumed);
        Assert.Equal((old.Id, old.ExecutionId), (job.Id, job.ExecutionId));
        Assert.NotEqual(old.LeaseToken, job.LeaseToken);
        Assert.Equal((2, 1, 50), (job.Attempts, job.Checkpoint, job.Progress));
        Assert.Equal("Read sample", Assert.Single(replacement.ReadResult(job)!.Summaries).Value);
    }

    [PostgresFact]
    public async Task AReplacementLeaseFencesTheOldLeasesWrites()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var (old, replacement) = await ExpireACheckpointedLeaseAsync(test);
        var resumed = Assert.IsType<JobSnapshot>(await replacement.ClaimAsync(default));

        // Act
        var staleWrites = new[]
        {
            await test.SystemJobs.RenewAsync(old, default),
            await test.SystemJobs.CheckpointAsync(old, 2, 80, "Stale progress", Partial, default),
            await test.SystemJobs.FinishAsync(old, WorkItemStatus.Failed, "Stale result", null, null, TimeSpan.Zero, default),
        };

        // Assert
        Assert.Equal([false, false, false], staleWrites);
        Assert.True(await replacement.FinishAsync(resumed, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
    }

    [PostgresFact]
    public async Task AnotherOwnerCannotSeeCancelOrReadARunningJob()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var running = await ClaimACheckpointedJobAsync(test);
        var otherQueue = test.QueueFor(test.OtherOwnerId);

        // Act
        var cancelled = await otherQueue.CancelAsync(running.Id, default);

        // Assert
        Assert.False(cancelled);
        Assert.Null(await otherQueue.GetAsync(running.Id, default));
        var checkpointed = Assert.IsType<JobSnapshot>(await test.Queue.GetAsync(running.Id, default));
        Assert.Throws<UnauthorizedAccessException>(() => otherQueue.ReadResult(checkpointed));
        Assert.False(await test.SystemJobs.IsCancellationRequestedAsync(running, default));
    }

    [PostgresFact]
    public async Task CancellingARunningJobSignalsItsCurrentLeaseAndStopsRenewal()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var running = await ClaimACheckpointedJobAsync(test);

        // Act
        var cancelled = await test.Queue.CancelAsync(running.Id, default);

        // Assert
        Assert.True(cancelled);
        Assert.True(await test.SystemJobs.IsCancellationRequestedAsync(running, default));
        Assert.False(await test.SystemJobs.IsCancellationRequestedAsync(running with { LeaseToken = Guid.NewGuid() }, default));
        Assert.False(await test.SystemJobs.RenewAsync(running, default));
    }

    [PostgresTheory]
    [InlineData(false, WorkItemStatus.Running)]
    [InlineData(true, WorkItemStatus.Cancelled)]
    public async Task AFinishThatRequiresCancellationAppliesOnlyAfterTheOwnerCancelsAndKeepsTheLastCheckpoint(
        bool ownerCancelled, WorkItemStatus expected)
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var running = await ClaimACheckpointedJobAsync(test);
        var cancellationAccepted = ownerCancelled ? await test.Queue.CancelAsync(running.Id, default) : (bool?)null;

        // Act
        var finished = await test.SystemJobs.FinishAsync(running, WorkItemStatus.Failed, "Stopped.", null,
            Partial with { SuccessfulSteps = 2 }, TimeSpan.Zero, default, requireCancellation: true);

        // Assert
        if (ownerCancelled)
        {
            Assert.True(cancellationAccepted);
        }
        Assert.Equal(ownerCancelled, finished);
        var job = Assert.IsType<JobSnapshot>(await test.Queue.GetAsync(running.Id, default));
        Assert.Equal((expected, 1, 50), (job.Status, job.Checkpoint, job.Progress));
        Assert.Equal(1, test.Queue.ReadResult(job)!.SuccessfulSteps);
    }

    [PostgresFact]
    public async Task CancellingAQueuedJobEndsItWithoutAnAttempt()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        await ClaimACheckpointedJobAsync(test);
        var queued = await test.EnqueueAsync("wait", "personal");

        // Act
        var cancelled = await test.Queue.CancelAsync(queued.Id, default);

        // Assert
        Assert.True(cancelled);
        var neverClaimed = Assert.IsType<JobSnapshot>(await test.Queue.GetAsync(queued.Id, default));
        Assert.Equal((WorkItemStatus.Cancelled, 0), (neverClaimed.Status, neverClaimed.Attempts));
    }

    [PostgresFact]
    public async Task ATransientRetryHoldsTheLaneHeadUntilItsDatabaseTime()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var first = await ClaimACheckpointedJobAsync(test);
        await test.EnqueueAsync("behind", "personal");

        // Act
        var finished = await test.SystemJobs.FinishAsync(first, WorkItemStatus.Queued, "Retry later.", "transient_failure",
            null, TimeSpan.FromMinutes(1), default);

        // Assert
        Assert.True(finished);
        Assert.Null(await test.SystemJobs.ClaimAsync(default));
        await using var db = test.Factory.CreateDbContext();
        var delayed = await db.Jobs.IgnoreQueryFilters().SingleAsync(job => job.Id == first.Id);
        Assert.True(delayed.AvailableAt - delayed.UpdatedAt >= TimeSpan.FromSeconds(59));
    }

    [PostgresFact]
    public async Task ADueTransientRetryResumesItsCheckpoint()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var (first, retryScheduled) = await RetryAfterATransientFailureAsync(test);

        // Act
        var resumed = await test.SystemJobs.ClaimAsync(default);

        // Assert
        Assert.True(retryScheduled);
        var job = Assert.IsType<JobSnapshot>(resumed);
        Assert.Equal((first.Id, 2, 1), (job.Id, job.Attempts, job.Checkpoint));
    }

    [PostgresFact]
    public async Task AnExplicitRetryOfAFailedJobKeepsItsCheckpointForItsOwnerOnlyAndQueuesBehindWaitingWork()
    {
        // Arrange
        await using var test = await JobTest.CreateAsync(postgres);
        var (first, retryScheduled) = await RetryAfterATransientFailureAsync(test);
        var behind = await test.EnqueueAsync("behind", "personal");
        var resumed = await test.SystemJobs.ClaimAsync(default) ?? throw new InvalidOperationException("No retry was claimed.");
        var finished = await test.SystemJobs.FinishAsync(resumed, WorkItemStatus.Failed, "Retry limit reached.", "transient_failure",
            null, TimeSpan.Zero, default);
        var (otherRetry, retry, again) = (await test.QueueFor(test.OtherOwnerId).RetryAsync(first.Id, default),
            await test.Queue.RetryAsync(first.Id, default), await test.Queue.RetryAsync(first.Id, default));

        // Act
        var next = await test.SystemJobs.ClaimAsync(default);

        // Assert
        Assert.True(retryScheduled);
        Assert.True(finished);
        Assert.Equal((first.Id, 2, 1), (resumed.Id, resumed.Attempts, resumed.Checkpoint));
        Assert.Equal(behind.Id, next?.Id);
        Assert.Null(otherRetry);
        var job = Assert.IsType<JobSnapshot>(retry);
        Assert.NotEqual(first.Id, job.Id);
        Assert.Equal((first.ExecutionId, 0, 1, 50), (job.ExecutionId, job.Attempts, job.Checkpoint, job.Progress));
        Assert.Equal("Read sample", Assert.Single(test.Queue.ReadResult(job)!.Summaries).Value);
        Assert.Equal(job.Id, again?.Id);
    }

    private static readonly JobResult Partial = new([new("sample", "Read", "Read sample")], [], 1, 0);

    private static readonly TabWorkRequest ClassifyRequest =
        new("first", "mail", "First", Kind: MailJobKinds.ClassifyMessages, ConnectionAlias: "personal");

    // Source jobs are stamped with this instant, plus any hours later a test asks for.
    private static readonly DateTimeOffset SourceJobTime = new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

    private static TabWorkRequest Digest(string id) => new(id, "messages", "Refresh Messages digest", Kind: MailJobKinds.DigestMessages);

    private static JobRegistration[] ModuleRegistrations() =>
    [
        .. TestJobRegistrations.Platform,
        .. new ServiceCollection().AddTestModuleJob().BuildServiceProvider().GetServices<JobRegistration>(),
    ];

    private static Job SourceJob(JobKind kind, string? alias, WorkItemStatus status, int hoursLater = 0)
    {
        var time = SourceJobTime.AddHours(hoursLater);
        return new()
        {
            Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), IdempotencyKey = Guid.NewGuid().ToString("N"),
            Kind = kind, ConnectionAlias = alias, Lane = alias ?? ":test", Status = status, Payload = "{}",
            CreatedAt = time, UpdatedAt = time, AvailableAt = time,
        };
    }

    private static async Task SaveJobsAsync(JobTest test, Guid owner, Job[] jobs)
    {
        await using var db = new OwnerContexts(test.Factory).CreateDbContext(owner);
        foreach (var job in jobs)
            job.OwnerId = owner;
        db.Jobs.AddRange(jobs);
        await db.SaveChangesAsync();
    }

    /// <summary>Runs one Messages digest to failure, then queues another that stays active.</summary>
    private static async Task<(JobSnapshot Failed, JobSnapshot Active, Guid Claimed, bool Finished)> FailADigestThenStartAnotherAsync(JobTest test)
    {
        var failed = await test.Queue.EnqueueAsync(Digest("failed"), replaySafe: true, default);
        var claim = await test.SystemJobs.ClaimAsync(default) ?? throw new InvalidOperationException("No digest was claimed.");
        var finished = await test.SystemJobs.FinishAsync(claim, WorkItemStatus.Failed, "Copilot failed.", "error", null, TimeSpan.Zero, default);
        var active = await test.Queue.EnqueueAsync(Digest("active"), replaySafe: true, default);
        return (failed, active, claim.Id, finished);
    }

    /// <summary>Claims a new job on the "personal" lane and saves a checkpoint at step 1, 50% done.</summary>
    private static async Task<JobSnapshot> ClaimACheckpointedJobAsync(JobTest test)
    {
        var item = await test.EnqueueAsync("run", "personal");
        var running = await test.SystemJobs.ClaimAsync(default);
        if (running is null || running.Id != item.Id)
        {
            throw new InvalidOperationException("The queued job was not claimed.");
        }
        if (!await test.SystemJobs.CheckpointAsync(running, 1, 50, "Saved partial progress.", Partial, default))
        {
            throw new InvalidOperationException("The claimed job could not be checkpointed.");
        }
        return running;
    }

    /// <summary>Expires a checkpointed job's lease and returns it with a replacement worker's store.</summary>
    private static async Task<(JobSnapshot Old, JobSystemStore Replacement)> ExpireACheckpointedLeaseAsync(JobTest test)
    {
        var old = await ClaimACheckpointedJobAsync(test);
        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, old.Id);
        return (old, test.CreateSystemJobs(1));
    }

    /// <summary>Finishes a checkpointed job as a transient failure and makes its delayed retry due now.</summary>
    private static async Task<(JobSnapshot First, bool Scheduled)> RetryAfterATransientFailureAsync(JobTest test)
    {
        var first = await ClaimACheckpointedJobAsync(test);
        var scheduled = await test.SystemJobs.FinishAsync(first, WorkItemStatus.Queued, "Retry later.", "transient_failure",
            null, TimeSpan.FromMinutes(1), default);
        await using var db = test.Factory.CreateDbContext();
        await db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "AvailableAt" = clock_timestamp() WHERE "Id" = {first.Id}""");
        return (first, scheduled);
    }

    private static Task ExpireAsync(TayOsDbContext db, Guid id) =>
        db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "LeaseUntil" = clock_timestamp() - interval '1 minute' WHERE "Id" = {id}""");

    private sealed class JobTest(PostgresTestDatabase database) : IAsyncDisposable
    {
        private readonly ProtectedCache _cache = new(new EphemeralDataProtectionProvider());
        public ProtectedJobData JobData { get; } = new(new EphemeralDataProtectionProvider());
        private readonly JobSignals _signals = new();
        public OwnerChanges Changes { get; } = new(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);
        public Guid OwnerId { get; } = Guid.NewGuid();
        public Guid OtherOwnerId { get; } = Guid.NewGuid();
        public IDbContextFactory<TayOsDbContext> Factory { get; } = database.CreateContextFactory([new JobsModel()]);
        public JobQueue Queue => QueueFor(OwnerId);
        public JobSystemStore SystemJobs => CreateSystemJobs(1);

        public JobQueue QueueFor(Guid ownerId, IEnumerable<JobRegistration>? registrations = null)
        {
            return new(new OwnerContexts(Factory).User(ownerId), _signals, JobData, Changes,
                registrations: registrations ?? TestJobRegistrations.Platform);
        }

        public JobSystemStore CreateSystemJobs(int capacity)
        {
            return new(new SystemDbContextFactory(Factory), QueueOptions(capacity), Changes, _signals, JobData);
        }

        private static IOptions<JobRunnerOptions> QueueOptions(int capacity) =>
            Options.Create(new JobRunnerOptions { MaxConcurrency = capacity });

        public Task<JobSnapshot> EnqueueAsync(string title, string alias, JobKind? kind = null) =>
            Queue.EnqueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", title,
                Kind: kind ?? MailJobKinds.ClassifyMessages, ConnectionAlias: alias), replaySafe: true, default);

        public static async Task<JobTest> CreateAsync(PostgresFixture postgres)
        {
            var test = new JobTest(await postgres.CreateAppMigratedAsync());
            try
            {
                foreach (var owner in new[] { test.OwnerId, test.OtherOwnerId })
                {
                    await using var db = test.Factory.CreateDbContext();
                    db.SetOwner(owner);
                    db.Owners.Add(new OwnerRecord { Id = owner, CreatedAtUtc = CreatedAt });
                    db.AccountConnections.AddRange(new[] { "personal", "workiq" }.Select(alias => new AccountConnection
                    {
                        OwnerId = owner, Alias = alias, Provider = "synthetic", CreatedAtUtc = CreatedAt
                    }));
                    await db.SaveChangesAsync();
                }
                return test;
            }
            catch
            {
                await test.DisposeAsync();
                throw;
            }
        }

        public ValueTask DisposeAsync() => database.DisposeAsync();
    }
}
