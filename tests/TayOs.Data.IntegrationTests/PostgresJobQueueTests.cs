using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class PostgresJobQueueTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task CompetingClaimsRespectGlobalCapacityAndLaneOrder()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var first = await test.EnqueueAsync("first", "personal");
        var second = await test.EnqueueAsync("second", "personal");
        var otherLane = await test.EnqueueAsync("calendar", "workiq");

        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => test.Queue.ClaimAsync(default)));
        var claim = Assert.Single(claims.OfType<JobSnapshot>());
        Assert.Equal(first.Id, claim.Id);
        Assert.Equal(1, claim.Attempts);

        var queue = test.CreateQueue(2);

        var secondClaim = Assert.IsType<JobSnapshot>(await queue.ClaimAsync(default));
        Assert.Equal(otherLane.Id, secondClaim.Id);
        Assert.Null(await queue.ClaimAsync(default));

        Assert.True(await queue.FinishAsync(claim, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
        Assert.Equal(second.Id, (await queue.ClaimAsync(default))?.Id);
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
        Assert.Equal(otherLane.Id, (await test.Queue.ClaimAsync(timeout.Token))?.Id);
    }

    [PostgresFact]
    public async Task SameAliasAcrossOwnersRunsInSeparateLanesButJobKindsShareAnOwnersLane()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var queue = test.CreateQueue(3);

        var head = await test.EnqueueAsync("Classify", "personal");
        var next = await test.EnqueueAsync("Sync", "personal", JobKind.SyncInbox);
        var otherOwner = await test.Queue.EnqueueAsync(test.OtherOwnerId,
            new TabWorkRequest("sync", "mail", "Sync", Kind: JobKind.SyncInbox, ConnectionAlias: "personal"), replaySafe: true, default);

        var firstClaim = Assert.IsType<JobSnapshot>(await queue.ClaimAsync(default));
        Assert.Equal(head.Id, firstClaim.Id);
        Assert.Equal(otherOwner.Id, (await queue.ClaimAsync(default))?.Id);
        Assert.Null(await queue.ClaimAsync(default));

        Assert.True(await queue.FinishAsync(firstClaim, WorkItemStatus.Completed, "Done.", null, null, TimeSpan.Zero, default));
        Assert.Equal(next.Id, (await queue.ClaimAsync(default))?.Id);
    }

    [PostgresFact]
    public async Task QueuePersistsOnlyTheHandlerPayloadNotTheFullRequest()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.Queue.EnqueueAsync(test.OwnerId,
            new TabWorkRequest("preview", "mail", "Review inbox", "Synthetic description",
                Detail: "UI-only detail", Kind: JobKind.BuildCleanupPreview, ConnectionAlias: "personal"), replaySafe: true, default);

        var job = Assert.IsType<JobSnapshot>(await test.Queue.GetAsync(test.OwnerId, item.Id, default));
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
        var original = await test.Queue.EnqueueAsync(test.OwnerId, new TabWorkRequest("unsafe", "mail", "Unsafe synthetic job"),
            replaySafe: false, default);
        Assert.Equal(original.Id, (await test.Queue.ClaimAsync(default))?.Id);
        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, original.Id);
        var recovered = Assert.IsType<JobSnapshot>(await test.Queue.ClaimAsync(default));
        Assert.Equal(WorkItemStatus.Failed, recovered.Status);
        Assert.Equal(1, recovered.Attempts);
        Assert.Contains("Reconcile", recovered.Message);
        Assert.Null(await test.Queue.RetryAsync(test.OwnerId, original.Id, default));
    }

    [PostgresFact]
    public async Task RecoveryHonorsCancellationPersistedBeforeTheWorkerStopped()
    {
        await using var test = await JobTest.CreateAsync(postgres);
        var item = await test.EnqueueAsync("cancel before recovery", "personal");
        var claimed = Assert.IsType<JobSnapshot>(await test.Queue.ClaimAsync(default));
        Assert.True(await test.Queue.CheckpointAsync(claimed, 1, 50, "Saved partial progress.", Partial, default));
        Assert.True(await test.Queue.CancelAsync(test.OwnerId, item.Id, default));

        await using var db = test.Factory.CreateDbContext();
        await ExpireAsync(db, claimed.Id);
        var recovered = Assert.IsType<JobSnapshot>(await test.Queue.ClaimAsync(default));
        Assert.Equal(WorkItemStatus.Cancelled, recovered.Status);
        Assert.Equal(1, recovered.Attempts);
        Assert.Equal(1, test.Queue.ReadResult(recovered)!.SuccessfulSteps);
    }

    private static readonly JobResult Partial = new([new("sample", "Read", "Read sample")], [], 1, 0);

    private static Task ExpireAsync(TayOsDbContext db, Guid id) =>
        db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "LeaseUntil" = clock_timestamp() - interval '1 minute' WHERE "Id" = {id}""");

    private sealed class JobTest(PostgresTestDatabase database) : IAsyncDisposable
    {
        private readonly ProtectedCache _cache = new(new EphemeralDataProtectionProvider());
        private readonly JobSignals _signals = new();
        public Guid OwnerId { get; } = Guid.NewGuid();
        public Guid OtherOwnerId { get; } = Guid.NewGuid();
        public IDbContextFactory<TayOsDbContext> Factory { get; } = database.CreateContextFactory();
        public PostgresJobQueue Queue => CreateQueue(1);

        public PostgresJobQueue CreateQueue(int capacity) => new(Factory, new OwnerScopedDbContextFactory(Factory),
            Options.Create(new JobRunnerOptions { MaxConcurrency = capacity }), _signals, _cache);

        public Task<JobSnapshot> EnqueueAsync(string title, string alias, JobKind kind = JobKind.ClassifyMessages) =>
            Queue.EnqueueAsync(OwnerId, new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail", title,
                Kind: kind, ConnectionAlias: alias), replaySafe: true, default);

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
                    db.MailboxAccounts.AddRange(new[] { "personal", "workiq" }.Select(alias => new MailboxAccount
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
