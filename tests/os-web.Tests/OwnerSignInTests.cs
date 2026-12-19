using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TayOs.Components.Panes.Mail;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class OwnerSignInTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task AppUserMigrationKeepsExistingOwnersUnclaimedAndMapsOnlyIssuerAndSubject()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var dbFactory = database.CreateContextFactory();
        await using (var db = dbFactory.CreateDbContext())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261216150000_InitialOwnerScopedPersistence");
        }

        var legacyOwner = Guid.NewGuid();
        var scopedFactory = new OwnerContexts(dbFactory);
        await using (var db = scopedFactory.CreateDbContext(legacyOwner))
        {
            db.Owners.Add(new OwnerRecord { Id = legacyOwner, CreatedAtUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        MailboxSelectionStore Selections(Guid owner) => new(new UserDbContextFactory(new TestCurrentUser(owner), scopedFactory.Factory));
        await Selections(legacyOwner).SaveAsync(new MailboxSelectionState { SelectedAlias = "legacy", UpdatedAtUtc = DateTimeOffset.UtcNow }, default);
        await using (var db = dbFactory.CreateDbContext())
        {
            await EnsureCreatedDatabaseUpgrader.MigrateAsync(db, NullLogger.Instance);
            Assert.Empty(await db.AppUsers.IgnoreQueryFilters().ToListAsync());
        }

        var users = new AppUserStore(dbFactory, TimeProvider.System);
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
        Assert.Equal("legacy", (await Selections(legacyOwner).LoadAsync(default)).SelectedAlias);
        Assert.Null((await Selections(ownerA).LoadAsync(default)).SelectedAlias);

        await using var owned = scopedFactory.CreateDbContext(ownerA);
        Assert.Equal(ownerA, (await owned.AppUsers.SingleAsync()).OwnerId);
        Assert.Null(await owned.AppUsers.SingleOrDefaultAsync(user => user.OwnerId == ownerB));
    }

    [PostgresFact]
    public async Task MailboxOperationsAndJobsRejectGuessedIdsAcrossOwners()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var dbFactory = database.CreateContextFactory();

        var users = new AppUserStore(dbFactory, TimeProvider.System);
        const string issuer = "https://login.example.test";
        const string email = "shared@example.test";
        var ownerA = await users.ResolveAsync(issuer, "alice", email, CancellationToken.None);
        var ownerB = await users.ResolveAsync(issuer, "bob", email, CancellationToken.None);
        var scopedFactory = new OwnerContexts(dbFactory);
        MailboxSelectionStore Selections(Guid owner) => new(new UserDbContextFactory(new TestCurrentUser(owner), scopedFactory.Factory));
        const string alias = "workiq";
        await Selections(ownerA).SaveAsync(new MailboxSelectionState { SelectedAlias = alias, UpdatedAtUtc = DateTimeOffset.UtcNow }, default);
        Assert.Null((await Selections(ownerB).LoadAsync(default)).SelectedAlias);
        await Selections(ownerB).SaveAsync(new MailboxSelectionState { SelectedAlias = alias, UpdatedAtUtc = DateTimeOffset.UtcNow }, default);
        MailboxOperationService operations(Guid owner) => new(scopedFactory.For(owner), CurrentUserScope.ForTest(owner), TimeProvider.System);
        using var prepared = JsonDocument.Parse(await operations(ownerA).PrepareReviewAsync(alias, "Inbox", 0));
        var operationId = prepared.RootElement.GetProperty("operationId").GetString()!;
        var unrelatedId = $"mail-{Guid.NewGuid():N}";
        Assert.Equal(
            WithRedactedOperationId(await operations(ownerB).CancelOperationAsync(unrelatedId), unrelatedId),
            WithRedactedOperationId(await operations(ownerB).CancelOperationAsync(operationId), operationId));
        Assert.Equal(
            WithRedactedOperationId(await operations(ownerB).ConfirmReviewAsync(unrelatedId, alias, true), unrelatedId),
            WithRedactedOperationId(await operations(ownerB).ConfirmReviewAsync(operationId, alias, true), operationId));
        await using (var db = scopedFactory.CreateDbContext(ownerA))
        {
            Assert.Equal(PreparedOperationStatus.Prepared, (await db.PreparedMailboxOperations.SingleAsync()).Status);
        }

        var options = Options.Create(new JobRunnerOptions());
        var changes = new OwnerChanges(TimeProvider.System, NullLogger<OwnerChanges>.Instance);
        var signals = new JobSignals();
        var cache = new ProtectedCache(new EphemeralDataProtectionProvider());
        var systemJobs = new PostgresJobSystemStore(dbFactory, options, changes, signals, cache);
        var jobs = JobsFor(ownerA);
        var otherJobs = JobsFor(ownerB);

        PostgresAgentOrchestrator JobsFor(Guid owner)
        {
            var user = new TestCurrentUser(owner);
            return new(new PostgresJobQueue(new UserDbContextFactory(user, scopedFactory.Factory), user, signals, cache, changes),
                [JobHandlerRegistration.For<DashboardJobPayload>(JobKind.AnalyzeDashboard, replaySafe: true)]);
        }
        var alicesJob = await jobs.QueueAsync(new TabWorkRequest("same-request", "test", "Alice's job"));
        Assert.Empty(await otherJobs.GetAllAsync());
        Assert.Null(await otherJobs.GetByIdAsync(alicesJob.Id));
        Assert.False(await otherJobs.CancelAsync(alicesJob.Id));
        var bobsJob = await otherJobs.QueueAsync(new TabWorkRequest("same-request", "test", "Bob's job"));
        Assert.NotEqual(alicesJob.Id, bobsJob.Id);
        Assert.Equal("Alice's job", Assert.Single(await jobs.GetAllAsync()).Title);
        Assert.Equal("Bob's job", Assert.Single(await otherJobs.GetAllAsync()).Title);

        var claim = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.Equal(alicesJob.Id, claim.Id.ToString());
        Assert.True(await systemJobs.FinishAsync(claim, WorkItemStatus.Failed, "Synthetic failure.", null, null, TimeSpan.Zero, default));
        Assert.Null(await otherJobs.RetryAsync(alicesJob.Id));
        Assert.NotNull(await jobs.RetryAsync(alicesJob.Id));
    }

    private static string WithRedactedOperationId(string response, string operationId) =>
        response.Replace(operationId, "(operation)", StringComparison.Ordinal);
}
