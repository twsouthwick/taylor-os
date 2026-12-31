using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;
using TayOs.Ai;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Data;

[Collection(AppHostCollection.Name)]
public sealed class CopilotSessionStoreTests(PostgresFixture postgres)
{
    private const string Secret = "SyntheticOpaqueToken321";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task StartingASessionRejectsAnotherOwnersJob()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var stores = new SessionStores(database.CreateContextFactory());
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var job = await AddJobAsync(stores.Contexts, alice, WorkItemStatus.Running, attempts: 1);
        await AddJobAsync(stores.Contexts, bob, WorkItemStatus.Running, attempts: 1);
        var store = stores.For(bob);

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.StartAsync(job, 1, "agent", null, default));
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppendingRequiresARunningSessionOwnedByTheCaller(bool isOwner)
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var stores = new SessionStores(database.CreateContextFactory());
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        await AddJobAsync(stores.Contexts, bob, WorkItemStatus.Running, attempts: 1);
        var job = await AddJobAsync(stores.Contexts, alice, WorkItemStatus.Running, attempts: 1);
        var status = isOwner ? CopilotSessionStatus.Completed : CopilotSessionStatus.Running;
        var session = await AddSessionAsync(stores.Contexts, alice, job, 1, status, isOwner ? Now : null);
        var store = stores.For(isOwner ? alice : bob);
        var payload = new JsonObject { ["text"] = "Refused reply." };

        // Act
        var appended = await store.AppendAsync(session, 2, CopilotSessionEventType.AssistantMessage, payload, default);

        // Assert
        Assert.False(appended);
        await using var db = stores.Contexts.CreateDbContext(alice);
        Assert.Equal([1L], await db.CopilotSessionEvents.Where(e => e.SessionId == session).Select(e => e.Sequence).ToListAsync());
    }

    [PostgresFact]
    public async Task AppendingTheSameSequenceTwiceViolatesTheUniqueConstraint()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var stores = new SessionStores(database.CreateContextFactory());
        var owner = Guid.NewGuid();
        var job = await AddJobAsync(stores.Contexts, owner, WorkItemStatus.Running, attempts: 1);
        var session = await AddSessionAsync(stores.Contexts, owner, job, 1, CopilotSessionStatus.Running, null);
        var store = stores.For(owner);
        var payload = new JsonObject { ["text"] = "Duplicate." };

        // Act & Assert
        await Assert.ThrowsAsync<DbUpdateException>(() => store.AppendAsync(session, 1, CopilotSessionEventType.AssistantMessage, payload, default));
    }

    [PostgresTheory]
    [InlineData(CopilotSessionEventType.UserMessage, """{"text":"Synthetic prompt. Authorization: Bearer SyntheticOpaqueToken321"}""")]
    [InlineData(CopilotSessionEventType.ToolCall, """{"tool":"count","arguments":{"api_key":"SyntheticOpaqueToken321","sender":"a@example.test"}}""")]
    [InlineData(CopilotSessionEventType.AssistantMessage, """{"text":"Synthetic reply."}""")]
    public async Task AppendingAnEventProtectsTheRedactedPayloadAtRest(CopilotSessionEventType type, string json)
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var stores = new SessionStores(factory);
        var owner = Guid.NewGuid();
        var job = await AddJobAsync(stores.Contexts, owner, WorkItemStatus.Running, attempts: 1);
        var store = stores.For(owner);
        var session = await store.StartAsync(job, 1, "synthetic-agent", "synthetic-model", default);
        stores.Time.Advance(TimeSpan.FromSeconds(1));
        var payload = JsonNode.Parse(json)!.AsObject();

        // Act
        var appended = await store.AppendAsync(session, 1, type, payload, default);

        // Assert
        Assert.True(appended);
        var entry = Assert.Single(await store.ReadEventsAsync(session, 0, 10, default));
        Assert.Equal((1L, type, Now.AddSeconds(1)), (entry.Sequence, entry.Type, entry.TimestampUtc));
        Assert.NotNull(entry.Payload);
        Assert.DoesNotContain(Secret, entry.Payload.ToJsonString(), StringComparison.Ordinal);
        if (type == CopilotSessionEventType.ToolCall)
        {
            Assert.Equal("a@example.test", (string?)entry.Payload["arguments"]!["sender"]);
        }
        await using var raw = await factory.CreateDbContextAsync();
        var stored = await raw.CopilotSessionEvents.IgnoreQueryFilters().Select(e => e.Payload).SingleAsync();
        Assert.DoesNotContain(entry.Payload.ToJsonString(), stored, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic", stored, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, stored, StringComparison.Ordinal);
    }

    [PostgresTheory]
    [InlineData(true, 0, new long[] { 1, 2, 3 })]
    [InlineData(true, 2, new long[] { 3 })]
    [InlineData(false, 0, new long[0])]
    public async Task EventPagesAreOwnerScopedAndOrderedAfterTheCursor(bool isOwner, long after, long[] expected)
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var stores = new SessionStores(database.CreateContextFactory());
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var job = await AddJobAsync(stores.Contexts, alice, WorkItemStatus.Running, attempts: 1);
        await AddJobAsync(stores.Contexts, bob, WorkItemStatus.Running, attempts: 1);
        var writer = stores.For(alice);
        var session = await writer.StartAsync(job, 1, "synthetic-agent", null, default);
        var reader = stores.For(isOwner ? alice : bob);

        // Act
        var (writes, events) = await ReadPageAsync();

        // Assert
        Assert.All(writes, accepted => Assert.True(accepted));
        Assert.Equal(expected, events.Select(e => e.Sequence));

        async Task<(List<bool> Writes, IReadOnlyList<CopilotSessionEventView> Events)> ReadPageAsync()
        {
            List<bool> writes = [];
            foreach (var sequence in new[] { 3, 1, 2 })
            {
                writes.Add(await writer.AppendAsync(session, sequence, CopilotSessionEventType.AssistantMessage,
                    new JsonObject { ["text"] = "Synthetic reply." }, default));
            }
            return (writes, await reader.ReadEventsAsync(session, after, 10, default));
        }
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LookingUpASessionByIdExposesItsMetadataOnlyToTheOwner(bool isOwner)
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var stores = new SessionStores(database.CreateContextFactory());
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var job = await AddJobAsync(stores.Contexts, alice, WorkItemStatus.Running, attempts: 1);
        await AddJobAsync(stores.Contexts, bob, WorkItemStatus.Running, attempts: 1);
        var session = await stores.For(alice).StartAsync(job, 1, "synthetic-agent", "synthetic-model", default);
        var reader = stores.For(isOwner ? alice : bob);

        // Act
        var view = await reader.GetAsync(session, default);

        // Assert
        if (isOwner)
        {
            Assert.NotNull(view);
            Assert.Equal((CopilotSessionStatus.Running, "synthetic-model", job), (view.Status, view.Model, view.JobId));
        }
        else
        {
            Assert.Null(view);
        }
    }

    [PostgresTheory]
    [InlineData(true, 1)]
    [InlineData(true, 10)]
    [InlineData(false, 10)]
    public async Task ListingSessionsFiltersByOwnerAndPrioritizesRunningSessionsBeforeApplyingTheLimit(bool readAlice, int limit)
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var stores = new SessionStores(database.CreateContextFactory());
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var aliceJob = await AddJobAsync(stores.Contexts, alice, WorkItemStatus.Running, attempts: 1);
        var finishedJob = await AddJobAsync(stores.Contexts, alice, WorkItemStatus.Completed, attempts: 1);
        var bobJob = await AddJobAsync(stores.Contexts, bob, WorkItemStatus.Running, attempts: 1);
        var running = await AddSessionAsync(stores.Contexts, alice, aliceJob, 1, CopilotSessionStatus.Running, null);
        var finished = await AddSessionAsync(stores.Contexts, alice, finishedJob, 1, CopilotSessionStatus.Completed, Now.AddSeconds(2));
        var bobSession = await AddSessionAsync(stores.Contexts, bob, bobJob, 1, CopilotSessionStatus.Running, null);
        var reader = stores.For(readAlice ? alice : bob);
        Guid[] expected = readAlice ? (limit == 1 ? [running] : [running, finished]) : [bobSession];

        // Act
        var sessions = await reader.ListAsync(limit, default);

        // Assert
        Assert.Equal(expected, sessions.Select(s => s.Id));
    }

    [PostgresFact]
    public async Task RetentionEndsAbandonedSessionsAndDeletesExpiredOnes()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var running = await AddJobAsync(contexts, alice, WorkItemStatus.Running, attempts: 2);
        var cancelled = await AddJobAsync(contexts, alice, WorkItemStatus.Cancelled, attempts: 1);
        var finished = await AddJobAsync(contexts, alice, WorkItemStatus.Completed, attempts: 1);
        var bobJob = await AddJobAsync(contexts, bob, WorkItemStatus.Completed, attempts: 1);
        var current = await AddSessionAsync(contexts, alice, running, 2, CopilotSessionStatus.Running, null);
        var abandoned = await AddSessionAsync(contexts, alice, running, 1, CopilotSessionStatus.Running, null);
        var stopped = await AddSessionAsync(contexts, alice, cancelled, 1, CopilotSessionStatus.Running, null);
        var expired = await AddSessionAsync(contexts, alice, finished, 1, CopilotSessionStatus.Completed, Now - TimeSpan.FromDays(8));
        var recent = await AddSessionAsync(contexts, alice, finished, 1, CopilotSessionStatus.Failed, Now - TimeSpan.FromDays(6));
        var bobSession = await AddSessionAsync(contexts, bob, bobJob, 1, CopilotSessionStatus.Completed, Now - TimeSpan.FromDays(1));

        var jobStates = new UserJobStateStore(contexts.User(alice), new ProtectedJobData(new EphemeralDataProtectionProvider()));
        var retention = new CopilotSessionRetention(new UnboundContexts(factory), jobStates,
            Options.Create(new CopilotSessionOptions { Retention = TimeSpan.FromDays(7) }));

        // Act
        await retention.PruneAsync(Now, default);

        // Assert
        await using var db = contexts.CreateDbContext(alice);
        var sessions = await db.CopilotSessions.ToDictionaryAsync(s => s.Id);
        Assert.Equal(new[] { current, abandoned, stopped, recent }.Order(), sessions.Keys.Order());
        Assert.Equal((CopilotSessionStatus.Running, null), (sessions[current].Status, sessions[current].EndedAtUtc));
        Assert.Equal((CopilotSessionStatus.Failed, Now), (sessions[abandoned].Status, sessions[abandoned].EndedAtUtc));
        Assert.Equal((CopilotSessionStatus.Cancelled, Now), (sessions[stopped].Status, sessions[stopped].EndedAtUtc));
        Assert.False(await db.CopilotSessionEvents.AnyAsync(e => e.SessionId == expired));
        Assert.True(await db.CopilotSessionEvents.AnyAsync(e => e.SessionId == recent));
        await using var other = contexts.CreateDbContext(bob);
        Assert.Equal(bobSession, await other.CopilotSessions.Select(s => s.Id).SingleAsync());
    }

    [PostgresFact]
    public async Task DeletingAJobCascadesToItsSessionsAndTheirEvents()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var contexts = new OwnerContexts(database.CreateContextFactory());
        var owner = Guid.NewGuid();
        var removed = await AddJobAsync(contexts, owner, WorkItemStatus.Running, attempts: 2);
        var kept = await AddJobAsync(contexts, owner, WorkItemStatus.Completed, attempts: 1);
        await AddSessionAsync(contexts, owner, removed, 1, CopilotSessionStatus.Failed, Now);
        await AddSessionAsync(contexts, owner, removed, 2, CopilotSessionStatus.Running, null);
        var survivingSession = await AddSessionAsync(contexts, owner, kept, 1, CopilotSessionStatus.Completed, Now);
        await using var db = contexts.CreateDbContext(owner);
        db.Jobs.Remove(await db.Jobs.SingleAsync(j => j.Id == removed));

        // Act
        await db.SaveChangesAsync();

        // Assert
        Assert.Equal(survivingSession, await db.CopilotSessions.Select(s => s.Id).SingleAsync());
        Assert.Equal(survivingSession, await db.CopilotSessionEvents.Select(e => e.SessionId).SingleAsync());
    }

    [PostgresFact]
    public async Task DeletingAnOwnerCascadesOnlyToThatOwnersSessionsAndEvents()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var aliceJob = await AddJobAsync(contexts, alice, WorkItemStatus.Completed, attempts: 1);
        var bobJob = await AddJobAsync(contexts, bob, WorkItemStatus.Completed, attempts: 1);
        await AddSessionAsync(contexts, alice, aliceJob, 1, CopilotSessionStatus.Completed, Now);
        var bobSession = await AddSessionAsync(contexts, bob, bobJob, 1, CopilotSessionStatus.Completed, Now);
        await using var db = contexts.CreateDbContext(alice);
        db.Owners.Remove(await db.Owners.SingleAsync());

        // Act
        await db.SaveChangesAsync();

        // Assert
        await using var all = await factory.CreateDbContextAsync();
        Assert.Equal([bobSession], await all.CopilotSessions.IgnoreQueryFilters().Select(s => s.Id).ToListAsync());
        Assert.Equal([bobSession], await all.CopilotSessionEvents.IgnoreQueryFilters().Select(e => e.SessionId).ToListAsync());
    }

    [PostgresFact]
    public async Task RemovingAConnectionDeletesItsSessionsAndTheOwnersCrossConnectionSessions()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync(includeAccounts: true);
        var factory = database.CreateAccountContextFactory();
        var contexts = new OwnerContexts(factory);
        var clock = new FakeTimeProvider(Now);
        var users = new AppUserStore(factory, clock);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var protection = new EphemeralDataProtectionProvider();
        var changes = new OwnerChanges(clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var jobStates = new UserJobStateStore(contexts.User(alice), new ProtectedJobData(protection));
        var accounts = await PostgresTestDatabase.CreateAccountStoreAsync("graph", alice, contexts.For(alice),
            protection, clock, changes, jobStates, new CopilotSessionLifecycle(jobStates));
        var tokens = new DelegatedTokens("synthetic-access", "synthetic-refresh", Now.AddHours(1), "client");
        await accounts.SaveGrantAsync(null, new ProviderAccount("first", "first@example.test"), tokens, default, MailAccountAccess.Read);
        await accounts.SaveGrantAsync(null, new ProviderAccount("second", "second@example.test"), tokens, default, MailAccountAccess.Read);
        var connections = (await accounts.LoadAllAsync(default)).Select(a => a.ConnectionId).ToList();
        var removed = await AddSessionAsync(contexts, alice,
            await AddJobAsync(contexts, alice, WorkItemStatus.Completed, 1, connections[0]), 1, CopilotSessionStatus.Completed, Now);
        var kept = await AddSessionAsync(contexts, alice,
            await AddJobAsync(contexts, alice, WorkItemStatus.Completed, 1, connections[1]), 1, CopilotSessionStatus.Completed, Now);
        var digest = await AddSessionAsync(contexts, alice,
            await AddJobAsync(contexts, alice, WorkItemStatus.Completed, 1), 1, CopilotSessionStatus.Completed, Now);
        var bobDigest = await AddSessionAsync(contexts, bob,
            await AddJobAsync(contexts, bob, WorkItemStatus.Completed, 1), 1, CopilotSessionStatus.Completed, Now);

        // Act
        var disconnected = await accounts.RemoveAsync(connections[0], default);

        // Assert
        Assert.True(disconnected);
        await using var all = await factory.CreateDbContextAsync();
        var remaining = await all.CopilotSessions.IgnoreQueryFilters().Select(s => s.Id).ToListAsync();
        Assert.Equal(new[] { kept, bobDigest }.Order(), remaining.Order());
        Assert.DoesNotContain(removed, remaining);
        Assert.DoesNotContain(digest, remaining);
    }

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
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var protection = new EphemeralDataProtectionProvider();
        var jobData = new ProtectedJobData(protection);
        var changes = new OwnerChanges(new FakeTimeProvider(Now), NullLogger<OwnerChanges>.Instance);
        var signals = new JobSignals();
        var (owner, other) = (Guid.NewGuid(), Guid.NewGuid());
        UserJobStateStore jobs(Guid id) => new(contexts.User(id), jobData);
        CopilotSessionStore sessions(Guid id) =>
            new(contexts.User(id), protection, TimeProvider.System, jobs(id));
        JobQueue queue(Guid id) => new(contexts.User(id), signals, jobData, changes, registrations: TestJobRegistrations.Platform);
        var systemJobs = new JobSystemStore(new SystemDbContextFactory(factory),
            Options.Create(new JobRunnerOptions { MaxConcurrency = 1 }), changes, signals, jobData,
            attemptObservers: [new CopilotSessionLifecycle(jobs(owner))]);
        foreach (var id in new[] { owner, other })
        {
            await using var db = contexts.CreateDbContext(id);
            db.Owners.Add(new OwnerRecord { Id = id, CreatedAtUtc = Now });
            db.AccountConnections.Add(new AccountConnection { OwnerId = id, Alias = "personal", Provider = "synthetic", CreatedAtUtc = Now });
            await db.SaveChangesAsync();
        }

        TabWorkRequest Request() => new(Guid.NewGuid().ToString("N"), "mail", "Classify",
            Kind: MailJobKinds.ClassifyMessages, ConnectionAlias: "personal");
        await queue(owner).EnqueueAsync(Request(), replaySafe: true, default);
        var claim = (await systemJobs.ClaimAsync(default))!;
        var session = await sessions(owner).StartAsync(claim.Id, claim.Attempts, "synthetic-agent", null, default);
        var otherJob = await queue(other).EnqueueAsync(Request(), replaySafe: true, default);
        var otherSession = await sessions(other).StartAsync(otherJob.Id, 1, "synthetic-agent", null, default);
        // Act
        var (cancelled, finished, view, appended, otherView) = await FinishAndAppendAsync();

        // Assert
        Assert.Equal(cancel ? true : (bool?)null, cancelled);
        Assert.Equal(expected != "Running", finished);
        Assert.NotNull(view);
        Assert.Equal(expected, view.Status.ToString());
        Assert.Equal(expected != "Running", view.EndedAtUtc is not null);
        Assert.Equal(expected == "Running", appended);
        Assert.Equal(CopilotSessionStatus.Running, otherView?.Status);

        async Task<(bool? Cancelled, bool Finished, CopilotSessionView? View, bool Appended, CopilotSessionView? OtherView)> FinishAndAppendAsync()
        {
            bool? cancelled = cancel ? await queue(owner).CancelAsync(claim.Id, default) : null;
            var finished = await systemJobs.FinishAsync(claim, status, "Done.", null, null, TimeSpan.Zero, default,
                requireCancellation);
            var store = sessions(owner);
            var view = await store.GetAsync(session, default);
            var appended = await store.AppendAsync(session, 1, CopilotSessionEventType.AssistantMessage,
                new JsonObject { ["text"] = "Late." }, default);
            return (cancelled, finished, view, appended, await sessions(other).GetAsync(otherSession, default));
        }
    }

    private sealed class SessionStores(IDbContextFactory<TayOsDbContext> factory)
    {
        private readonly EphemeralDataProtectionProvider _protection = new();

        public OwnerContexts Contexts { get; } = new(factory);
        public FakeTimeProvider Time { get; } = new(Now);

        public CopilotSessionStore For(Guid owner)
        {
            var user = Contexts.User(owner);
            return new(user, _protection, Time, new UserJobStateStore(user, new ProtectedJobData(_protection)));
        }
    }

    private sealed class UnboundContexts(IDbContextFactory<TayOsDbContext> factory) : ISystemDbContextFactory
    {
        public async Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken ct) => await factory.CreateDbContextAsync(ct);
    }

    private static async Task<Guid> AddJobAsync(OwnerContexts contexts, Guid owner, WorkItemStatus status, int attempts,
        string? alias = null)
    {
        await using var db = contexts.CreateDbContext(owner);
        if (!await db.Owners.AnyAsync())
        {
            db.Owners.Add(new OwnerRecord { Id = owner, CreatedAtUtc = Now });
        }

        var id = Guid.NewGuid();
        db.Jobs.Add(new Job
        {
            Id = id, ExecutionId = id, OwnerId = owner, Lane = "", IdempotencyKey = id.ToString("N"), Payload = "{}", ConnectionAlias = alias,
            Status = status, Attempts = attempts, CreatedAt = Now, UpdatedAt = Now, AvailableAt = Now,
            CompletedAt = status is WorkItemStatus.Running ? null : Now
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> AddSessionAsync(OwnerContexts contexts, Guid owner, Guid job, int attempt,
        CopilotSessionStatus status, DateTimeOffset? endedAt)
    {
        await using var db = contexts.CreateDbContext(owner);
        var id = Guid.NewGuid();
        db.CopilotSessions.Add(new CopilotSession
        {
            Id = id, OwnerId = owner, JobId = job, Attempt = attempt, Agent = "synthetic-agent", Status = status,
            StartedAtUtc = (endedAt ?? Now) - TimeSpan.FromMinutes(1), EndedAtUtc = endedAt
        });
        db.CopilotSessionEvents.Add(new CopilotSessionEvent
        {
            OwnerId = owner, SessionId = id, Sequence = 1, Type = CopilotSessionEventType.AssistantMessage,
            TimestampUtc = endedAt ?? Now, Payload = "protected"
        });
        await db.SaveChangesAsync();
        return id;
    }
}
