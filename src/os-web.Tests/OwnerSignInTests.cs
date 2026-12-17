using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

public sealed class OwnerSignInTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task AppUserMigrationKeepsExistingOwnersUnclaimedAndMapsOnlyIssuerAndSubject()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var dbFactory = database.CreateContextFactory();
        await using (var db = dbFactory.CreateDbContext())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261216150000_InitialOwnerScopedPersistence");
        }

        var legacyOwner = Guid.NewGuid();
        var scopedFactory = new OwnerScopedDbContextFactory(dbFactory);
        await using (var db = scopedFactory.CreateDbContext(legacyOwner))
        {
            db.Owners.Add(new OwnerRecord { Id = legacyOwner, CreatedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var selections = new MailboxSelectionStore(scopedFactory);
        selections.Save(legacyOwner, new MailboxSelectionState { SelectedAlias = "legacy", UpdatedAtUtc = DateTimeOffset.UtcNow });
        await using (var db = dbFactory.CreateDbContext())
        {
            await EnsureCreatedDatabaseUpgrader.MigrateAsync(db, NullLogger.Instance);
            Assert.Empty(await db.AppUsers.IgnoreQueryFilters().ToListAsync());
        }

        var users = new AppUserStore(dbFactory);
        const string issuer = "https://login.example.test/first-tenant";
        const string subject = "first-user";
        const string email = "shared@example.test";
        var concurrentSignIns = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => users.ResolveAsync(issuer, subject, email, CancellationToken.None)));
        var ownerA = Assert.Single(concurrentSignIns.Distinct());
        var ownerB = await users.ResolveAsync(issuer, "FIRST-USER", email, CancellationToken.None);
        var differentIssuer = await users.ResolveAsync("https://login.example.test/other-tenant", subject, email, CancellationToken.None);
        Assert.Equal(4, new[] { legacyOwner, ownerA, ownerB, differentIssuer }.Distinct().Count());
        Assert.Equal(ownerA, await users.ResolveAsync(issuer, subject, "changed@example.test", CancellationToken.None));
        Assert.Equal("legacy", selections.Load(legacyOwner).SelectedAlias);
        Assert.Null(selections.Load(ownerA).SelectedAlias);

        await using var owned = scopedFactory.CreateDbContext(ownerA);
        Assert.Equal(ownerA, (await owned.AppUsers.SingleAsync()).OwnerId);
        Assert.Null(await owned.AppUsers.SingleOrDefaultAsync(user => user.OwnerId == ownerB));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MailboxOperationsAndJobsRejectGuessedIdsAcrossOwners()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var dbFactory = database.CreateContextFactory();
        await using (var db = dbFactory.CreateDbContext())
        {
            await EnsureCreatedDatabaseUpgrader.MigrateAsync(db, NullLogger.Instance);
        }

        var users = new AppUserStore(dbFactory);
        const string issuer = "https://login.example.test";
        const string email = "shared@example.test";
        var ownerA = await users.ResolveAsync(issuer, "alice", email, CancellationToken.None);
        var ownerB = await users.ResolveAsync(issuer, "bob", email, CancellationToken.None);
        var scopedFactory = new OwnerScopedDbContextFactory(dbFactory);
        var selections = new MailboxSelectionStore(scopedFactory);
        const string alias = "workiq";
        selections.Save(ownerA, new MailboxSelectionState { SelectedAlias = alias, UpdatedAtUtc = DateTimeOffset.UtcNow });
        Assert.Null(selections.Load(ownerB).SelectedAlias);
        selections.Save(ownerB, new MailboxSelectionState { SelectedAlias = alias, UpdatedAtUtc = DateTimeOffset.UtcNow });
        var operations = new MailboxOperationService(new MailboxAuthService(new Microsoft.Extensions.Configuration.ConfigurationManager()), scopedFactory);
        using var prepared = JsonDocument.Parse(operations.PrepareReview(ownerA, alias, "Inbox", 0));
        var operationId = prepared.RootElement.GetProperty("operationId").GetString()!;
        var unrelatedId = $"mail-{Guid.NewGuid():N}";
        Assert.Equal(
            WithRedactedOperationId(operations.CancelOperation(ownerB, unrelatedId), unrelatedId),
            WithRedactedOperationId(operations.CancelOperation(ownerB, operationId), operationId));
        Assert.Equal(
            WithRedactedOperationId(await operations.ConfirmReviewAsync(ownerB, unrelatedId, alias, true), unrelatedId),
            WithRedactedOperationId(await operations.ConfirmReviewAsync(ownerB, operationId, alias, true), operationId));
        await using (var db = scopedFactory.CreateDbContext(ownerA))
        {
            Assert.Equal(PreparedOperationStatus.Prepared, (await db.PreparedMailboxOperations.SingleAsync()).Status);
        }

        var queue = new PostgresJobQueue(dbFactory, scopedFactory, Options.Create(new JobRunnerOptions()), new JobSignals());
        var jobs = new PostgresAgentOrchestrator(queue, scopedFactory,
            [JobHandlerRegistration.For<DashboardJobPayload>(JobKind.AnalyzeDashboard, replaySafe: true)]);
        var alicesJob = await jobs.QueueAsync(ownerA, new TabWorkRequest("same-request", "test", "Alice's job"));
        Assert.Empty(await jobs.GetAllAsync(ownerB));
        Assert.Null(await jobs.GetByIdAsync(ownerB, alicesJob.Id));
        Assert.False(await jobs.CancelAsync(ownerB, alicesJob.Id));
        var bobsJob = await jobs.QueueAsync(ownerB, new TabWorkRequest("same-request", "test", "Bob's job"));
        Assert.NotEqual(alicesJob.Id, bobsJob.Id);
        Assert.Equal("Alice's job", Assert.Single(await jobs.GetAllAsync(ownerA)).Title);
        Assert.Equal("Bob's job", Assert.Single(await jobs.GetAllAsync(ownerB)).Title);

        var claim = Assert.IsType<Job>(await queue.ClaimAsync(default));
        Assert.Equal(alicesJob.Id, claim.Id.ToString());
        Assert.True(await queue.FinishAsync(claim, WorkItemStatus.Failed, "Synthetic failure.", null, null, TimeSpan.Zero, default));
        Assert.Null(await jobs.RetryAsync(ownerB, alicesJob.Id));
        Assert.NotNull(await jobs.RetryAsync(ownerA, alicesJob.Id));
    }

    [Fact]
    public void OwnerClaimRequiresAnAuthenticatedUnambiguousIdentity()
    {
        var claim = new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString());
        Assert.Null(OwnerIdentity.GetOwnerId(new ClaimsPrincipal(new ClaimsIdentity([claim]))));
        Assert.Null(OwnerIdentity.GetOwnerId(new ClaimsPrincipal(new ClaimsIdentity([claim, claim], "Test"))));
        Assert.Equal(Guid.Parse(claim.Value), OwnerIdentity.GetOwnerId(new ClaimsPrincipal(new ClaimsIdentity([claim], "Test"))));
    }

    [Fact]
    public async Task BlazorRequestsFromOtherOriginsAreRejected()
    {
        var origins = new DashboardOrigins("https://dashboard.example");
        async Task<int> SendAsync(string path, params string[] origin)
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("127.0.0.1", 5001);
            context.Request.Path = path;
            if (origin.Length > 0)
            {
                context.Request.Headers.Origin = origin;
            }

            var reached = false;
            await origins.RejectUntrustedAsync(context, _ => { reached = true; return Task.CompletedTask; });
            return reached ? StatusCodes.Status200OK : context.Response.StatusCode;
        }

        Assert.Equal(StatusCodes.Status200OK, await SendAsync("/_blazor"));
        Assert.Equal(StatusCodes.Status200OK, await SendAsync("/_blazor", "https://127.0.0.1:5001"));
        Assert.Equal(StatusCodes.Status200OK, await SendAsync("/_blazor/negotiate", "HTTPS://127.0.0.1:5001"));
        Assert.Equal(StatusCodes.Status200OK, await SendAsync("/_blazor", "https://dashboard.example"));
        foreach (var untrusted in new[] { "https://127.0.0.1:5002", "http://127.0.0.1:5001", "https://sibling.example", "null", "https://127.0.0.1:5001/path" })
        {
            Assert.Equal(StatusCodes.Status403Forbidden, await SendAsync("/_blazor", untrusted));
        }

        Assert.Equal(StatusCodes.Status403Forbidden, await SendAsync("/_blazor/disconnect", "https://127.0.0.1:5001", "https://127.0.0.1:5001"));
        Assert.Equal(StatusCodes.Status200OK, await SendAsync("/sign-in", "https://sibling.example"));
        Assert.Throws<InvalidOperationException>(() => new DashboardOrigins("http://dashboard.example"));
        Assert.Throws<InvalidOperationException>(() => new DashboardOrigins("*"));
    }

    [Fact]
    public async Task SignOutRemovesTheServerSessionAndAbortsItsConnectionsAndCircuits()
    {
        var clock = new ManualClock();
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), clock);
        var owner = Guid.NewGuid();
        var sessionId = await sessions.StoreAsync(Ticket(owner));
        var ticket = await sessions.RetrieveAsync(sessionId);
        Assert.Equal(sessionId, OwnerSessions.GetSessionId(ticket!.Principal));
        var tab = new FakeConnection("tab");
        Assert.True(sessions.Connect(sessionId, tab));
        sessions.RegisterCircuit("circuit", owner, sessionId, tab.ConnectionId);
        Assert.True(sessions.OwnsCircuit("circuit", owner, sessionId));

        var otherSession = await sessions.StoreAsync(Ticket(owner));
        await sessions.RemoveAsync(sessionId);

        Assert.True(tab.Aborted);
        Assert.Null(await sessions.RetrieveAsync(sessionId));
        Assert.False(sessions.IsActive(sessionId));
        Assert.False(sessions.OwnsCircuit("circuit", owner, sessionId));
        Assert.False(sessions.Connect(sessionId, new FakeConnection("late")));
        Assert.True(sessions.IsActive(otherSession));

        // Signing in as someone else over the same cookie session drops the previous owner's tabs.
        var bobTab = new FakeConnection("bob-tab");
        Assert.True(sessions.Connect(otherSession, bobTab));
        sessions.RegisterCircuit("other", owner, otherSession, bobTab.ConnectionId);
        await sessions.RenewAsync(otherSession, Ticket(Guid.NewGuid()));
        Assert.True(bobTab.Aborted);
        Assert.False(sessions.OwnsCircuit("other", owner, otherSession));
        Assert.True(sessions.IsActive(otherSession));

        clock.Advance(OidcSignIn.SessionLifetime);
        Assert.False(sessions.IsActive(otherSession));
    }

    [Fact]
    public async Task CircuitRegistryForgetsCircuitsBlazorCanNoLongerReconnectOrResume()
    {
        var clock = new ManualClock();
        var options = new CircuitOptions
        {
            DisconnectedCircuitMaxRetained = 1,
            PersistedCircuitInMemoryMaxRetained = 1,
            DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(1),
            PersistedCircuitInMemoryRetentionPeriod = TimeSpan.FromMinutes(9)
        };
        var sessions = new OwnerSessions(Options.Create(options), clock);
        var owner = Guid.NewGuid();
        var sessionId = await sessions.StoreAsync(Ticket(owner));
        for (var i = 0; i < 3; i++)
        {
            sessions.RegisterCircuit($"circuit-{i}", owner, sessionId, $"connection-{i}");
        }

        // Live circuits are bounded by open connections, so they are never evicted.
        Assert.Equal(3, sessions.CircuitCount);
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            sessions.Disconnect(sessionId, $"connection-{i}", $"circuit-{i}");
        }

        Assert.Equal(2, sessions.CircuitCount);
        Assert.False(sessions.OwnsCircuit("circuit-0", owner, sessionId));
        Assert.True(sessions.OwnsCircuit("circuit-1", owner, sessionId));

        // Reattaching keeps a reconnected circuit alive; the rest expire after both retention windows.
        sessions.AttachCircuit("circuit-2", "connection-new");
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(sessions.OwnsCircuit("circuit-1", owner, sessionId));
        Assert.True(sessions.OwnsCircuit("circuit-2", owner, sessionId));
        Assert.False(sessions.OwnsCircuit("circuit-2", Guid.NewGuid(), sessionId));
        Assert.Equal(1, sessions.CircuitCount);
    }

    [Theory]
    [InlineData("application/x-www-form-urlencoded", null)]
    [InlineData("multipart/form-data; boundary=taylor", "--taylor\r\nContent-Disposition: form-data; name=\"circuitId\"\r\n\r\nunterminated")]
    [InlineData("application/x-www-form-urlencoded", "other=1")]
    [InlineData("application/x-www-form-urlencoded", "circuitId=a&circuitId=b")]
    public async Task MalformedCircuitDisconnectFormsAreBadRequests(string contentType, string? body)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/_blazor/disconnect";
        context.Request.ContentType = contentType;
        // More fields than FormOptions.ValueCountLimit makes the form reader throw InvalidDataException.
        body ??= string.Join('&', Enumerable.Range(0, 1100).Select(i => $"f{i}=1"));
        context.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
        var reachedBlazor = false;

        await OwnerCircuitFilter.AuthorizeDisconnectAsync(context, _ =>
        {
            reachedBlazor = true;
            return Task.CompletedTask;
        });

        Assert.False(reachedBlazor);
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    private static AuthenticationTicket Ticket(Guid owner) => new(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], "Test")),
        new AuthenticationProperties(), OidcSignIn.CookieScheme);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeConnection(string connectionId) : HubCallerContext
    {
        public bool Aborted { get; private set; }
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => null;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;
    }

    private static string WithRedactedOperationId(string response, string operationId) =>
        response.Replace(operationId, "(operation)", StringComparison.Ordinal);
}
