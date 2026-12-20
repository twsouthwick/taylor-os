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
using TayOs.Services.News;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class PostgresJobQueueTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task EnqueuePublishesOnlyAfterTheJobIsVisibleToAnotherConnection()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var found = false;
        var watch = test.Changes.Watch(test.OwnerId, ChangeTopic.Jobs);
        using var registration = watch.RegisterChangeCallback(_ =>
        {
            using var db = test.Factory.CreateDbContext();
            db.SetOwner(test.OwnerId);
            found = db.Jobs.Any(job => job.OwnerId == test.OwnerId);
        }, null);

        var request = new TabWorkRequest("first", "mail", "First", Kind: MailJobKinds.ClassifyMessages, ConnectionAlias: "personal");
        var job = await test.Queue.EnqueueAsync(request, replaySafe: true, default);

        Assert.True(watch.HasChanged);
        Assert.True(found);
        var fresh = test.Changes.Watch(test.OwnerId, ChangeTopic.Jobs);
        Assert.Equal(job.Id, (await test.Queue.EnqueueAsync(request, replaySafe: true, default)).Id);
        Assert.False(fresh.HasChanged);
    }

    [PostgresFact]
    public async Task CompetingClaimsRespectGlobalCapacityAndLaneOrder()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var first = await test.EnqueueAsync("first", "personal");
        var second = await test.EnqueueAsync("second", "personal");
        var otherLane = await test.EnqueueAsync("calendar", "workiq");
        Assert.Null(first.ExecutionUser);

        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => test.SystemJobs.ClaimAsync(default)));
        var claim = Assert.Single(claims.OfType<JobSnapshot>());
        Assert.Equal(first.Id, claim.Id);
        Assert.Equal(1, claim.Attempts);
        Assert.Equal(test.OwnerId, claim.ExecutionUser?.Id);

        var systemJobs = test.CreateSystemJobs(2);

        var secondClaim = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.Equal(otherLane.Id, secondClaim.Id);
        Assert.Null(await systemJobs.ClaimAsync(default));

        Assert.True(await systemJobs.FinishAsync(claim, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
        Assert.Equal(second.Id, (await systemJobs.ClaimAsync(default))?.Id);
    }

    [PostgresFact]
    public async Task MessagesDigestRequestsShareOneActiveJobOnTheirOwnLane()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var queue = test.Queue;
        var systemJobs = test.CreateSystemJobs(3);
        var mail = await test.EnqueueAsync("Classify", "personal");
        var first = await queue.EnqueueAsync(Digest("first"), replaySafe: true, default);

        Assert.Equal(first.Id, (await queue.EnqueueAsync(Digest("second"), replaySafe: true, default)).Id);
        Assert.Equal(first.Id, (await queue.EnqueueAsync(Digest("second"), replaySafe: true, default)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(Digest("with a connection") with { ConnectionAlias = "personal" }, replaySafe: true, default));
        var otherOwner = await test.QueueFor(test.OtherOwnerId).EnqueueAsync(Digest("other owner"), replaySafe: true, default);
        Assert.NotEqual(first.Id, otherOwner.Id);
        Assert.Null(first.ConnectionAlias);

        // The digest's lane doesn't wait behind mailbox jobs.
        var claims = new[] { await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default) };
        Assert.Equal(new[] { mail.Id, first.Id, otherOwner.Id }.Order(), claims.Select(claim => claim!.Id).Order());

        var digest = claims.Single(claim => claim!.Id == first.Id)!;
        Assert.True(await systemJobs.FinishAsync(digest, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
        Assert.NotEqual(first.Id, (await queue.EnqueueAsync(Digest("third"), replaySafe: true, default)).Id);

        static TabWorkRequest Digest(string id) => new(id, "messages", "Refresh Messages digest", Kind: MailJobKinds.DigestMessages);
    }

    [PostgresFact]
    public async Task AModuleKindIsStoredByNameAndAdmittedByItsRegistration()
    {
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
        Assert.Equal(first.Id, (await queue.EnqueueAsync(Request("second", "personal"), replaySafe: true, default)).Id);
        var otherConnection = await queue.EnqueueAsync(Request("third", "workiq"), replaySafe: true, default);
        Assert.NotEqual(first.Id, otherConnection.Id);
        var other = await queue.EnqueueAsync(Request("other", "personal") with { Kind = unregistered }, replaySafe: true, default);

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
        var claims = new[] { await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default), await systemJobs.ClaimAsync(default) };
        Assert.Equal(new[] { mail.Id, first.Id }.Order(), claims.OfType<JobSnapshot>().Select(claim => claim.Id).Order());

        TabWorkRequest Request(string id, string alias) => new(id, "module", "Refresh", Kind: refresh, ConnectionAlias: alias);
    }

    [PostgresFact]
    public async Task AModuleQueuesOwnerWideJobsWithThePayloadItBuilds()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        JobRegistration[] registrations =
        [
            .. TestJobRegistrations.Platform,
            .. new ServiceCollection().AddTestModuleJob().BuildServiceProvider().GetServices<JobRegistration>(),
        ];
        var queue = test.QueueFor(test.OwnerId, registrations);
        var request = new TabWorkRequest("module", "module", "Module digest", "synthetic", Kind: TestModuleJobHandler.Kind);

        var job = await queue.EnqueueAsync(request, replaySafe: true, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            queue.EnqueueAsync(request with { Id = "with-alias", ConnectionAlias = "personal" }, replaySafe: true, default));

        var saved = (await queue.GetAsync(job.Id, default))!;
        Assert.Equal((TestModuleJobHandler.Kind, null), (saved.Kind, saved.ConnectionAlias));
        Assert.Equal(new TestModulePayload("module", "Module digest", "Note: synthetic"), JsonSerializer.Deserialize<TestModulePayload>(saved.Payload));
        await using var db = test.Factory.CreateDbContext();
        Assert.Equal(":test-module", (await db.Jobs.IgnoreQueryFilters().SingleAsync(j => j.Id == job.Id)).Lane);
    }

    [PostgresFact]
    public async Task NewsDigestPersistsForItsOwnerAndAFailedRefreshDoesNotReplaceIt()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var queue = test.Queue;
        var systemJobs = test.SystemJobs;
        var first = await queue.EnqueueAsync(Request("first"), replaySafe: true, default);
        Assert.Equal(first.Id, (await queue.EnqueueAsync(Request("duplicate"), replaySafe: true, default)).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(Request("mail") with { ConnectionAlias = "personal" }, replaySafe: true, default));

        var end = new DateTimeOffset(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
        var digest = new NewsGroupedDigest(end.AddDays(-1), end, "fixture", "v1",
            [new([new("Synthetic report.", ["a1"])], [new("a1", "https://news.example/a", "news.example", false, "hash", end.AddHours(-1))],
                false, 1, end.AddHours(-1))], false);
        var claim = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.Equal(first.Id, claim.Id);
        Assert.True(await systemJobs.FinishAsync(claim, WorkItemStatus.Completed, "Done.", null,
            new JobResult([], [], 1, 0) { NewsDigest = digest }, TimeSpan.Zero, default));
        await queue.EnqueueAsync(Request("second"), replaySafe: true, default);
        var second = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.True(await systemJobs.FinishAsync(second, WorkItemStatus.Failed, "Invalid citations.", "invalid_ai_output",
            null, TimeSpan.Zero, default));

        var saved = Assert.IsType<NewsGroupedDigest>(await test.NewsDigests(test.OwnerId).ReadLatestAsync(default));
        Assert.Equal(JsonSerializer.Serialize(digest), JsonSerializer.Serialize(saved));
        Assert.Null(await test.NewsDigests(test.OtherOwnerId).ReadLatestAsync(default));

        static TabWorkRequest Request(string id) => new(id, "news", "Refresh News digest", Kind: NewsJobKinds.DigestNews);
    }

    [PostgresFact]
    public async Task NewsDigestOnlyReadsEligibleOwnerArticlesInItsWindow()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var end = new DateTimeOffset(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
        var internalUrl = "https://internal.example/feed";
        await using (var db = new OwnerContexts(test.Factory).CreateDbContext(test.OwnerId))
        {
            Add(db, test.OwnerId, "start", end.AddDays(-1));
            Add(db, test.OwnerId, "end", end);
            Add(db, test.OwnerId, "duplicate", end.AddSeconds(-1), articleUrl: "https://news.example/end");
            Add(db, test.OwnerId, "bad-url", end.AddSeconds(-2), articleUrl: "https://user:password@news.example/end");
            Add(db, test.OwnerId, "blank", end.AddSeconds(-3), excerpt: " \t ");
            Add(db, test.OwnerId, "too-old", end.AddDays(-1).AddSeconds(-1));
            Add(db, test.OwnerId, "future", end.AddSeconds(1));
            Add(db, test.OwnerId, "private", end, isPrivate: true);
            Add(db, test.OwnerId, "internal", end, feedUrl: internalUrl);
            await db.SaveChangesAsync();
        }
        await using (var db = new OwnerContexts(test.Factory).CreateDbContext(test.OtherOwnerId))
        {
            Add(db, test.OtherOwnerId, "another-owner", end);
            await db.SaveChangesAsync();
        }

        var articles = await test.NewsDigests(test.OwnerId).ReadInputsAsync(end.AddDays(-1), end, [internalUrl], 2, default);

        Assert.Equal(["https://news.example/end", "https://news.example/start"], articles.Select(article => article.Url.AbsoluteUri));

        void Add(TayOsDbContext db, Guid owner, string key, DateTimeOffset published, bool isPrivate = false,
            string? feedUrl = null, string? articleUrl = null, string excerpt = "Synthetic text.")
        {
            var feed = new NewsSubscription { OwnerId = owner, FeedUrl = feedUrl ?? $"https://news.example/feed/{key}", Title = key };
            db.NewsSubscriptions.Add(feed);
            db.NewsEntries.Add(new NewsEntry
            {
                OwnerId = owner, SubscriptionId = feed.Id, Key = key, ContentHash = "hash", Title = key, FeedTitle = key,
                Url = articleUrl ?? $"https://news.example/{key}", Excerpt = excerpt, FromPrivateFeed = isPrivate,
                FirstSeenAtUtc = end, PublishedAtUtc = published
            });
        }
    }

    [PostgresFact]
    public async Task RetryingAFailedDigestWhileAnotherIsActiveIsAcknowledgedAsThatJob()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var queue = test.Queue;
        var systemJobs = test.CreateSystemJobs(3);
        var failed = await queue.EnqueueAsync(Digest("failed"), replaySafe: true, default);
        var claim = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.Equal(failed.Id, claim.Id);
        Assert.True(await systemJobs.FinishAsync(claim, WorkItemStatus.Failed, "Copilot failed.", "error", null, TimeSpan.Zero, default));
        var active = await queue.EnqueueAsync(Digest("active"), replaySafe: true, default);

        Assert.Equal(active.Id, (await queue.RetryAsync(failed.Id, default))?.Id);
        Assert.Equal(active.Id, (await queue.RetryAsync(failed.Id, default))?.Id);

        // Once nothing is active, the same retry key still returns that job rather than starting another.
        var running = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.True(await systemJobs.FinishAsync(running, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
        Assert.Equal(active.Id, (await queue.RetryAsync(failed.Id, default))?.Id);

        static TabWorkRequest Digest(string id) => new(id, "messages", "Refresh Messages digest", Kind: MailJobKinds.DigestMessages);
    }

    [PostgresFact]
    public async Task LockedLaneHeadIsSkippedWithoutOvertakingIt()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var head = await test.EnqueueAsync("head", "personal");
        await test.EnqueueAsync("behind head", "personal");
        var otherLane = await test.EnqueueAsync("different lane", "workiq");

        await using var db = test.Factory.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM jobs WHERE "Id" = {head.Id} FOR UPDATE""");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(otherLane.Id, (await test.SystemJobs.ClaimAsync(timeout.Token))?.Id);
    }

    [PostgresFact]
    public async Task SameAliasAcrossOwnersRunsInSeparateLanesButJobKindsShareAnOwnersLane()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var systemJobs = test.CreateSystemJobs(3);

        var head = await test.EnqueueAsync("Classify", "personal");
        var next = await test.EnqueueAsync("Sync", "personal", MailJobKinds.SyncInbox);
        var otherOwner = await test.QueueFor(test.OtherOwnerId).EnqueueAsync(new TabWorkRequest("sync", "mail", "Sync", Kind: MailJobKinds.SyncInbox, ConnectionAlias: "personal"), replaySafe: true, default);

        var firstClaim = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.Equal(head.Id, firstClaim.Id);
        Assert.Equal(otherOwner.Id, (await systemJobs.ClaimAsync(default))?.Id);
        Assert.Null(await systemJobs.ClaimAsync(default));

        Assert.True(await systemJobs.FinishAsync(firstClaim, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
        Assert.Equal(next.Id, (await systemJobs.ClaimAsync(default))?.Id);
    }

    [PostgresFact]
    public async Task QueuePersistsOnlyTheHandlerPayloadNotTheFullRequest()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.Queue.EnqueueAsync(new TabWorkRequest("preview", "mail", "Review inbox", "Synthetic description",
                Detail: "UI-only detail", Kind: MailJobKinds.BuildCleanupPreview, ConnectionAlias: "personal"), replaySafe: true, default);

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
        await using var test = await JobTest.CreateAsync(postgres);
        var original = await test.Queue.EnqueueAsync(new TabWorkRequest("unsafe", "mail", "Unsafe synthetic job"),
            replaySafe: false, default);
        Assert.Equal(original.Id, (await test.SystemJobs.ClaimAsync(default))?.Id);
        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, original.Id);
        var recovered = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.Equal(WorkItemStatus.Failed, recovered.Status);
        Assert.Equal(1, recovered.Attempts);
        Assert.Contains("Reconcile", recovered.Message);
        Assert.Null(await test.Queue.RetryAsync(original.Id, default));
    }

    [PostgresFact]
    public async Task RecoveryHonorsCancellationPersistedBeforeTheWorkerStopped()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.EnqueueAsync("cancel before recovery", "personal");
        var claimed = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.True(await test.SystemJobs.CheckpointAsync(claimed, 1, 50, "Saved partial progress.", Partial, default));
        Assert.True(await test.Queue.CancelAsync(item.Id, default));

        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, claimed.Id);
        var recovered = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.Equal(WorkItemStatus.Cancelled, recovered.Status);
        Assert.Equal(1, recovered.Attempts);
        Assert.Equal(1, test.Queue.ReadResult(recovered)!.SuccessfulSteps);
    }

    [PostgresFact]
    public async Task AReplacementLeaseResumesTheCheckpointAndFencesTheOldLease()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        await test.EnqueueAsync("restart", "personal");
        var old = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.True(await test.SystemJobs.CheckpointAsync(old, 1, 50, "Saved partial progress.", Partial, default));
        Assert.Null(await test.SystemJobs.ClaimAsync(default));

        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, old.Id);
        var replacement = test.CreateSystemJobs(1);
        var resumed = Assert.IsType<JobSnapshot>(await replacement.ClaimAsync(default));
        Assert.Equal(old.Id, resumed.Id);
        Assert.Equal(old.ExecutionId, resumed.ExecutionId);
        Assert.NotEqual(old.LeaseToken, resumed.LeaseToken);
        Assert.Equal((2, 1, 50), (resumed.Attempts, resumed.Checkpoint, resumed.Progress));
        Assert.Equal("Read sample", Assert.Single(replacement.ReadResult(resumed)!.Summaries).Value);
        Assert.False(await test.SystemJobs.RenewAsync(old, default));
        Assert.False(await test.SystemJobs.CheckpointAsync(old, 2, 80, "Stale progress", Partial, default));
        Assert.False(await test.SystemJobs.FinishAsync(old, WorkItemStatus.Failed, "Stale result", null, null, TimeSpan.Zero, default));
        Assert.True(await replacement.FinishAsync(resumed, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
    }

    [PostgresFact]
    public async Task OnlyTheOwnerCanCancelAndFinalizationKeepsTheLastCheckpoint()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.EnqueueAsync("run", "personal");
        var queued = await test.EnqueueAsync("wait", "personal");
        var running = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.Equal(item.Id, running.Id);
        Assert.True(await test.SystemJobs.CheckpointAsync(running, 1, 50, "Saved partial progress.", Partial, default));
        var otherQueue = test.QueueFor(test.OtherOwnerId);
        Assert.Null(await otherQueue.GetAsync(running.Id, default));
        Assert.False(await otherQueue.CancelAsync(running.Id, default));
        var checkpointed = Assert.IsType<JobSnapshot>(await test.Queue.GetAsync(running.Id, default));
        Assert.Throws<UnauthorizedAccessException>(() => otherQueue.ReadResult(checkpointed));
        Assert.False(await test.SystemJobs.IsCancellationRequestedAsync(running, default));
        Assert.False(await test.SystemJobs.FinishAsync(running, WorkItemStatus.Failed, "Lease lost.", null, null,
            TimeSpan.Zero, default, requireCancellation: true));

        Assert.True(await test.Queue.CancelAsync(queued.Id, default));
        Assert.True(await test.Queue.CancelAsync(running.Id, default));
        Assert.True(await test.SystemJobs.IsCancellationRequestedAsync(running, default));
        Assert.False(await test.SystemJobs.IsCancellationRequestedAsync(running with { LeaseToken = Guid.NewGuid() }, default));
        Assert.False(await test.SystemJobs.RenewAsync(running, default));
        Assert.True(await test.SystemJobs.FinishAsync(running, WorkItemStatus.Failed, "Stopped.", null,
            Partial with { SuccessfulSteps = 2 }, TimeSpan.Zero, default, requireCancellation: true));
        var cancelled = Assert.IsType<JobSnapshot>(await test.Queue.GetAsync(running.Id, default));
        Assert.Equal((WorkItemStatus.Cancelled, 1, 50), (cancelled.Status, cancelled.Checkpoint, cancelled.Progress));
        Assert.Equal(1, test.Queue.ReadResult(cancelled)!.SuccessfulSteps);
        var neverClaimed = Assert.IsType<JobSnapshot>(await test.Queue.GetAsync(queued.Id, default));
        Assert.Equal((WorkItemStatus.Cancelled, 0), (neverClaimed.Status, neverClaimed.Attempts));
    }

    [PostgresFact]
    public async Task RetryingALaneHeadWaitsForDatabaseTimeAndAnExplicitRetryKeepsItsCheckpoint()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        await test.EnqueueAsync("retry", "personal");
        var behind = await test.EnqueueAsync("behind", "personal");
        var first = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.True(await test.SystemJobs.CheckpointAsync(first, 1, 50, "Saved partial progress.", Partial, default));
        Assert.True(await test.SystemJobs.FinishAsync(first, WorkItemStatus.Queued, "Retry later.", "transient_failure",
            null, TimeSpan.FromMinutes(1), default));
        Assert.Null(await test.SystemJobs.ClaimAsync(default));

        await using var db = test.Factory.CreateDbContext();
        var delayed = await db.Jobs.IgnoreQueryFilters().SingleAsync(job => job.Id == first.Id);
        Assert.True(delayed.AvailableAt - delayed.UpdatedAt >= TimeSpan.FromSeconds(59));
        await db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "AvailableAt" = clock_timestamp() WHERE "Id" = {first.Id}""");
        var resumed = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.Equal((first.Id, 2, 1), (resumed.Id, resumed.Attempts, resumed.Checkpoint));
        Assert.True(await test.SystemJobs.FinishAsync(resumed, WorkItemStatus.Failed, "Retry limit reached.", "transient_failure",
            null, TimeSpan.Zero, default));
        Assert.Null(await test.QueueFor(test.OtherOwnerId).RetryAsync(first.Id, default));
        var retry = Assert.IsType<JobSnapshot>(await test.Queue.RetryAsync(first.Id, default));
        Assert.NotEqual(first.Id, retry.Id);
        Assert.Equal((first.ExecutionId, 0, 1, 50), (retry.ExecutionId, retry.Attempts, retry.Checkpoint, retry.Progress));
        Assert.Equal("Read sample", Assert.Single(test.Queue.ReadResult(retry)!.Summaries).Value);
        Assert.Equal(retry.Id, (await test.Queue.RetryAsync(first.Id, default))?.Id);
        Assert.Equal(behind.Id, (await test.SystemJobs.ClaimAsync(default))?.Id);
    }

    [PostgresFact]
    public async Task ConfirmationRequiresAnOwnedCompletedPreviewWithASavedPlan()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var preview = await test.EnqueueAsync("preview", "personal", MailJobKinds.BuildCleanupPreview);
        var confirm = new TabWorkRequest("confirmed", "mail", "Apply cleanup", Kind: MailJobKinds.ApplyCleanupPlan,
            ConnectionAlias: "workiq", PreviewJobId: preview.Id, ConfirmationDigest: "digest");
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Queue.EnqueueAsync(confirm, false, default));
        var running = Assert.IsType<JobSnapshot>(await test.SystemJobs.ClaimAsync(default));
        Assert.True(await test.SystemJobs.FinishAsync(running, WorkItemStatus.Completed, "Preview saved.", null, Partial,
            TimeSpan.Zero, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.QueueFor(test.OtherOwnerId).EnqueueAsync(confirm, false, default));

        // A completed preview job alone isn't enough: the owner confirms its saved plan (see CleanupPlanStoreTests).
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.Queue.EnqueueAsync(confirm, false, default));
        await using var db = test.Factory.CreateDbContext();
        Assert.False(await db.Jobs.IgnoreQueryFilters().AnyAsync(j => j.Kind == MailJobKinds.ApplyCleanupPlan));
    }

    [PostgresFact]
    public async Task CalendarConfirmationBindsBothConnectionsAndCanOnlyBeConsumedOnce()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var scopes = new OwnerContexts(test.Factory);
        var source = new CalendarConnection("personal", Guid.NewGuid(), 0);
        var destination = new CalendarConnection("workiq", Guid.NewGuid(), 0);
        await using (var db = await scopes.CreateDbContextAsync(test.OwnerId))
        {
            foreach (var connection in new[] { source, destination })
            {
                db.ConnectedAccounts.Add(new ConnectedAccount
                {
                    OwnerId = test.OwnerId, ConnectionId = connection.Alias, Revision = connection.Revision,
                    Provider = ConnectedAccountProviders.Graph, ProviderAccountId = connection.Alias, ProtectedTokens = [1],
                    Capabilities = ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar
                });
            }
            await db.SaveChangesAsync();
        }

        var request = new CalendarChangeRequest(new(destination.Alias, "destination-calendar"), new(2026, 10, 1),
            new(2026, 11, 1), new(source.Alias, "source-calendar"));
        var queue = test.Queue;
        var systemJobs = test.SystemJobs;
        var confirmExpired = await CompletePreviewAsync(source, TimeSpan.FromMinutes(-1));
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => queue.EnqueueAsync(confirmExpired, false, default));
        var confirm = await CompletePreviewAsync(source, TimeSpan.FromMinutes(15));
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => test.QueueFor(test.OtherOwnerId).EnqueueAsync(confirm, false, default));
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => queue.EnqueueAsync(confirm with { ConnectionAlias = source.Alias }, false, default));
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => queue.EnqueueAsync(confirm with { CalendarChange = request with { Until = new(2026, 12, 1) } }, false, default));

        await using (var db = await scopes.CreateDbContextAsync(test.OwnerId))
        {
            db.ConnectionCacheGenerations.Add(new ConnectionCacheGeneration { OwnerId = test.OwnerId, ConnectionId = source.Alias, Generation = 1 });
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => queue.EnqueueAsync(confirm, false, default));

        var fresh = await CompletePreviewAsync(source with { Generation = 1 }, TimeSpan.FromMinutes(15));
        var apply = await queue.EnqueueAsync(fresh, replaySafe: true, default);
        Assert.False(apply.ReplaySafe);
        Assert.Equal("Untouched", Assert.Single(queue.ReadResult(apply)!.Summaries).Value);
        Assert.True(await queue.CancelAsync(apply.Id, default));
        await Assert.ThrowsAsync<CalendarChangeRejectedException>(() => queue.EnqueueAsync(fresh with { Id = "again" }, false, default));
        Assert.Null(await queue.RetryAsync(apply.Id, default));

        async Task<TabWorkRequest> CompletePreviewAsync(CalendarConnection sourceScope, TimeSpan expiration)
        {
            var pending = await queue.EnqueueAsync(new(Guid.NewGuid().ToString("N"), "Calendar", "Preview", Kind: CalendarJobKinds.PreviewCalendarChanges,
                    ConnectionAlias: destination.Alias) { CalendarChange = request }, replaySafe: true, default);
            var running = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
            Assert.Equal(pending.Id, running.Id);
            var plan = new CalendarChangePlan(test.OwnerId, pending.Id, TimeProvider.System.GetUtcNow() + expiration, request,
                destination, sourceScope, new("Destination", "Source", [new("event", "Add", "Synthetic", "October")], []));
            Assert.True(await systemJobs.FinishAsync(running, WorkItemStatus.Completed, "Preview saved", null,
                Partial.WithCalendarPlan(plan), TimeSpan.Zero, default));
            return new("confirm", "Calendar", "Apply", Kind: CalendarJobKinds.ApplyCalendarChanges, PreviewJobId: pending.Id);
        }
    }

    private static readonly JobResult Partial = new([new("sample", "Read", "Read sample")], [], 1, 0);

    private static Task ExpireAsync(TayOsDbContext db, Guid id) =>
        db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "LeaseUntil" = clock_timestamp() - interval '1 minute' WHERE "Id" = {id}""");

    [PostgresTheory]
    [InlineData(WorkItemStatus.Completed, false, false, "Completed")]
    [InlineData(WorkItemStatus.Failed, false, false, "Failed")]
    [InlineData(WorkItemStatus.Queued, false, false, "Failed")]
    [InlineData(WorkItemStatus.Reconnect, false, false, "Failed")]
    [InlineData(WorkItemStatus.Completed, true, false, "Cancelled")]
    [InlineData(WorkItemStatus.Completed, false, true, "Running")]
    public async Task FinishingAJobEndsItsAttemptsCopilotSessionsWithItsFinalStatus(WorkItemStatus status, bool cancel,
        bool requireCancellation, string expected)
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var cache = new ProtectedCache(new EphemeralDataProtectionProvider());
        CopilotSessionStore sessions(Guid owner) =>
            new(new OwnerContexts(test.Factory).For(owner), new TestCurrentUser(owner), cache, TimeProvider.System);
        await test.EnqueueAsync("Classify", "personal");
        var claim = (await test.SystemJobs.ClaimAsync(default))!;
        var session = await sessions(test.OwnerId).StartAsync(claim.Id, claim.Attempts, "synthetic-agent", null, default);
        var otherJob = await test.QueueFor(test.OtherOwnerId).EnqueueAsync(new TabWorkRequest("other", "mail", "Other",
            Kind: MailJobKinds.ClassifyMessages, ConnectionAlias: "personal"), replaySafe: true, default);
        var other = await sessions(test.OtherOwnerId).StartAsync(otherJob.Id, 1, "synthetic-agent", null, default);
        if (cancel)
        {
            Assert.True(await test.Queue.CancelAsync(claim.Id, default));
        }

        Assert.Equal(expected != "Running", await test.SystemJobs.FinishAsync(claim, status, "Done.", null, null, TimeSpan.Zero, default,
            requireCancellation));

        var view = (await sessions(test.OwnerId).GetAsync(session, default))!;
        Assert.Equal(expected, view.Status.ToString());
        Assert.Equal(expected != "Running", view.EndedAtUtc is not null);
        Assert.Equal(expected == "Running", await sessions(test.OwnerId).AppendAsync(session, 1,
            CopilotSessionEventType.AssistantMessage, new System.Text.Json.Nodes.JsonObject { ["text"] = "Late." }, default));
        Assert.Equal(CopilotSessionStatus.Running, (await sessions(test.OtherOwnerId).GetAsync(other, default))!.Status);
    }

    private sealed class JobTest(PostgresTestDatabase database) : IAsyncDisposable
    {
        private readonly ProtectedCache _cache = new(new EphemeralDataProtectionProvider());
        private readonly JobSignals _signals = new();
        public OwnerChanges Changes { get; } = new(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);
        public Guid OwnerId { get; } = Guid.NewGuid();
        public Guid OtherOwnerId { get; } = Guid.NewGuid();
        public IDbContextFactory<TayOsDbContext> Factory { get; } = database.CreateContextFactory();
        public PostgresJobQueue Queue => QueueFor(OwnerId);
        public PostgresJobSystemStore SystemJobs => CreateSystemJobs(1);
        public NewsGroupedDigestStore NewsDigests(Guid owner) => new(new OwnerContexts(Factory).For(owner), _cache);

        public PostgresJobQueue QueueFor(Guid ownerId, IEnumerable<JobRegistration>? registrations = null)
        {
            var user = new TestCurrentUser(ownerId);
            return new(new UserDbContextFactory(user, Factory), user, _signals, _cache, Changes,
                registrations: registrations ?? TestJobRegistrations.Platform);
        }

        public PostgresJobSystemStore CreateSystemJobs(int capacity) => new(Factory, QueueOptions(capacity), Changes, _signals, _cache);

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
                    db.Owners.Add(new OwnerRecord { Id = owner, CreatedAtUtc = DateTimeOffset.UtcNow });
                    db.AccountConnections.AddRange(new[] { "personal", "workiq" }.Select(alias => new AccountConnection
                    {
                        OwnerId = owner, Alias = alias, Provider = "synthetic", CreatedAtUtc = DateTimeOffset.UtcNow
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
