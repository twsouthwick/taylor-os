using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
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
    public async Task SessionsAreOwnerScopedOrderedRedactedAndProtected()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var time = new FakeTimeProvider(Now);
        var protection = new EphemeralDataProtectionProvider();
        var jobData = new ProtectedJobData(protection);
        CopilotSessionStore store(Guid owner) => new(contexts.For(owner), new TestCurrentUser(owner),
            protection, time, new PostgresJobStateStore(contexts.For(owner), jobData));
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var aliceJob = await AddJobAsync(contexts, alice, WorkItemStatus.Running, attempts: 1);
        var bobJob = await AddJobAsync(contexts, bob, WorkItemStatus.Running, attempts: 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store(bob).StartAsync(aliceJob, 1, "agent", null, default));
        var session = await store(alice).StartAsync(aliceJob, 1, "synthetic-agent", "synthetic-model", default);
        var bobSession = await store(bob).StartAsync(bobJob, 1, "synthetic-agent", null, default);
        Assert.True(await store(alice).AppendAsync(session, 1, CopilotSessionEventType.UserMessage,
            new JsonObject { ["text"] = $"Synthetic prompt. Authorization: Bearer {Secret}" }, default));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await store(alice).AppendAsync(session, 2, CopilotSessionEventType.ToolCall,
            new JsonObject { ["tool"] = "count", ["arguments"] = new JsonObject { ["api_key"] = Secret, ["sender"] = "a@example.test" } }, default));
        Assert.True(await store(alice).AppendAsync(session, 3, CopilotSessionEventType.AssistantMessage,
            new JsonObject { ["text"] = "Synthetic reply." }, default));

        // Another owner can't append to, list, read or find the session, and a sequence can't be written twice.
        Assert.False(await store(bob).AppendAsync(session, 4, CopilotSessionEventType.AssistantMessage,
            new JsonObject { ["text"] = "Intruder." }, default));
        await Assert.ThrowsAsync<DbUpdateException>(() => store(alice).AppendAsync(session, 2, CopilotSessionEventType.AssistantMessage,
            new JsonObject { ["text"] = "Duplicate." }, default));
        await Assert.ThrowsAsync<ArgumentException>(() => store(alice).AppendAsync(session, 4, CopilotSessionEventType.RunFailed,
            new JsonObject { ["error"] = "timeout", ["message"] = Secret }, default));
        Assert.Empty(await store(bob).ReadEventsAsync(session, 0, 10, default));
        Assert.Null(await store(bob).GetAsync(session, default));
        Assert.Equal([bobSession], (await store(bob).ListAsync(10, default)).Select(s => s.Id));

        var events = await store(alice).ReadEventsAsync(session, 0, 10, default);
        Assert.Equal([1L, 2L, 3L], events.Select(e => e.Sequence));
        Assert.Equal(Now.AddSeconds(1), events[1].TimestampUtc);
        Assert.Equal("a@example.test", (string?)events[1].Payload!["arguments"]!["sender"]);
        Assert.Equal([3L], (await store(alice).ReadEventsAsync(session, 2, 10, default)).Select(e => e.Sequence));
        Assert.DoesNotContain(Secret, string.Join('\n', events.Select(e => e.Payload!.ToJsonString())), StringComparison.Ordinal);
        await using (var raw = await factory.CreateDbContextAsync())
        {
            var stored = await raw.CopilotSessionEvents.IgnoreQueryFilters().Select(e => e.Payload).ToListAsync();
            Assert.Equal(3, stored.Count);
            Assert.All(stored, payload =>
            {
                Assert.DoesNotContain("Synthetic", payload, StringComparison.Ordinal);
                Assert.DoesNotContain(Secret, payload, StringComparison.Ordinal);
            });
        }

        var view = await store(alice).GetAsync(session, default);
        Assert.Equal((CopilotSessionStatus.Running, "synthetic-model", aliceJob), (view!.Status, view.Model, view.JobId));
        Assert.Equal(CopilotSessionStatus.Running, (await store(bob).GetAsync(bobSession, default))!.Status);

        // A running session is listed before newer finished ones, even when the limit would otherwise drop it.
        var finished = await store(alice).StartAsync(await AddJobAsync(contexts, alice, WorkItemStatus.Completed, attempts: 1),
            1, "synthetic-agent", null, default);
        await using (var db = contexts.CreateDbContext(alice))
        {
            await db.CopilotSessions.Where(s => s.Id == finished).ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Status, CopilotSessionStatus.Completed).SetProperty(s => s.EndedAtUtc, Now.AddSeconds(2)));
        }
        Assert.Equal([session], (await store(alice).ListAsync(1, default)).Select(s => s.Id));
        Assert.Equal([session, finished], (await store(alice).ListAsync(10, default)).Select(s => s.Id));
    }

    [PostgresFact]
    public async Task RetentionEndsAbandonedSessionsDeletesExpiredOnesAndDeletionCascades()
    {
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

        var jobStates = new PostgresJobStateStore(contexts.For(alice), new ProtectedJobData(new EphemeralDataProtectionProvider()));
        await new CopilotSessionRetention(new UnboundContexts(factory), jobStates,
            Options.Create(new CopilotSessionOptions { Retention = TimeSpan.FromDays(7) })).PruneAsync(Now, default);

        await using (var db = contexts.CreateDbContext(alice))
        {
            var sessions = await db.CopilotSessions.ToDictionaryAsync(s => s.Id);
            Assert.Equal(new[] { current, abandoned, stopped, recent }.Order(), sessions.Keys.Order());
            Assert.Equal((CopilotSessionStatus.Running, null), (sessions[current].Status, sessions[current].EndedAtUtc));
            Assert.Equal((CopilotSessionStatus.Failed, Now), (sessions[abandoned].Status, sessions[abandoned].EndedAtUtc));
            Assert.Equal((CopilotSessionStatus.Cancelled, Now), (sessions[stopped].Status, sessions[stopped].EndedAtUtc));
            Assert.False(await db.CopilotSessionEvents.AnyAsync(e => e.SessionId == expired));
            Assert.True(await db.CopilotSessionEvents.AnyAsync(e => e.SessionId == recent));

            // Deleting a job deletes its sessions and their events.
            db.Jobs.Remove(await db.Jobs.SingleAsync(j => j.Id == running));
            await db.SaveChangesAsync();
            Assert.Equal(new[] { recent, stopped }.Order(), (await db.CopilotSessions.Select(s => s.Id).ToListAsync()).Order());
        }

        // Deleting an owner deletes all of their sessions and nobody else's.
        await using (var db = contexts.CreateDbContext(alice))
        {
            db.Owners.Remove(await db.Owners.SingleAsync());
            await db.SaveChangesAsync();
        }

        await using var all = await factory.CreateDbContextAsync();
        Assert.Equal([bobSession], await all.CopilotSessions.IgnoreQueryFilters().Select(s => s.Id).ToListAsync());
        Assert.Equal([bobSession], await all.CopilotSessionEvents.IgnoreQueryFilters().Select(e => e.SessionId).ToListAsync());
    }

    [PostgresFact]
    public async Task RemovingAConnectionDeletesItsSessionsAndTheOwnersCrossConnectionSessions()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var clock = new FakeTimeProvider(Now);
        var users = new AppUserStore(factory, clock);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var protection = new EphemeralDataProtectionProvider();
        var changes = new OwnerChanges(clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var jobStates = new PostgresJobStateStore(contexts.For(alice), new ProtectedJobData(protection));
        ConnectedAccountStore accounts(Guid owner) => new(contexts.For(owner), new TestCurrentUser(owner), protection, clock, changes,
            jobLifecycle: jobStates, removalObservers: [new CopilotSessionLifecycle(jobStates)]);
        var tokens = new DelegatedTokens("synthetic-access", "synthetic-refresh", Now.AddHours(1), "client");
        await accounts(alice).SaveAsync("graph", null, new ProviderAccount("first", "first@example.test"), tokens, default);
        await accounts(alice).SaveAsync("graph", null, new ProviderAccount("second", "second@example.test"), tokens, default);
        var connections = (await accounts(alice).ListAsync(default)).Select(a => a.Id).ToList();
        var removed = await AddSessionAsync(contexts, alice,
            await AddJobAsync(contexts, alice, WorkItemStatus.Completed, 1, connections[0]), 1, CopilotSessionStatus.Completed, Now);
        var kept = await AddSessionAsync(contexts, alice,
            await AddJobAsync(contexts, alice, WorkItemStatus.Completed, 1, connections[1]), 1, CopilotSessionStatus.Completed, Now);
        var digest = await AddSessionAsync(contexts, alice,
            await AddJobAsync(contexts, alice, WorkItemStatus.Completed, 1), 1, CopilotSessionStatus.Completed, Now);
        var bobDigest = await AddSessionAsync(contexts, bob,
            await AddJobAsync(contexts, bob, WorkItemStatus.Completed, 1), 1, CopilotSessionStatus.Completed, Now);

        Assert.Equal("graph", await accounts(alice).RemoveAsync(connections[0], default));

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
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerContexts(factory);
        var protection = new EphemeralDataProtectionProvider();
        var jobData = new ProtectedJobData(protection);
        var changes = new OwnerChanges(new FakeTimeProvider(Now), NullLogger<OwnerChanges>.Instance);
        var signals = new JobSignals();
        var (owner, other) = (Guid.NewGuid(), Guid.NewGuid());
        PostgresJobStateStore jobs(Guid id) => new(contexts.For(id), jobData);
        CopilotSessionStore sessions(Guid id) =>
            new(contexts.For(id), new TestCurrentUser(id), protection, TimeProvider.System, jobs(id));
        PostgresJobQueue queue(Guid id) => new(new UserDbContextFactory(new TestCurrentUser(id), factory), new TestCurrentUser(id),
            signals, jobData, changes, registrations: TestJobRegistrations.Platform);
        var system = new CurrentUserScope();
        system.MarkSystem();
        var systemJobs = new PostgresJobSystemStore(new SystemDbContextFactory(system, factory),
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
        if (cancel)
        {
            Assert.True(await queue(owner).CancelAsync(claim.Id, default));
        }

        Assert.Equal(expected != "Running", await systemJobs.FinishAsync(claim, status, "Done.", null, null, TimeSpan.Zero, default,
            requireCancellation));

        var view = (await sessions(owner).GetAsync(session, default))!;
        Assert.Equal(expected, view.Status.ToString());
        Assert.Equal(expected != "Running", view.EndedAtUtc is not null);
        Assert.Equal(expected == "Running", await sessions(owner).AppendAsync(session, 1,
            CopilotSessionEventType.AssistantMessage, new JsonObject { ["text"] = "Late." }, default));
        Assert.Equal(CopilotSessionStatus.Running, (await sessions(other).GetAsync(otherSession, default))!.Status);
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
