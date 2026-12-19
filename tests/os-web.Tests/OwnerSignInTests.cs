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
        var scopedFactory = new OwnerDatabase(dbFactory);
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
        Assert.Equal("legacy", selections.Load(legacyOwner).SelectedAlias);
        Assert.Null(selections.Load(ownerA).SelectedAlias);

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
        var scopedFactory = new OwnerDatabase(dbFactory);
        var selections = new MailboxSelectionStore(scopedFactory);
        const string alias = "workiq";
        selections.Save(ownerA, new MailboxSelectionState { SelectedAlias = alias, UpdatedAtUtc = DateTimeOffset.UtcNow });
        Assert.Null(selections.Load(ownerB).SelectedAlias);
        selections.Save(ownerB, new MailboxSelectionState { SelectedAlias = alias, UpdatedAtUtc = DateTimeOffset.UtcNow });
        var operations = new MailboxOperationService(scopedFactory, TimeProvider.System);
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

        var options = Options.Create(new JobRunnerOptions());
        var changes = new OwnerChanges(TimeProvider.System, NullLogger<OwnerChanges>.Instance);
        var queue = new PostgresJobQueue(scopedFactory, options, new JobSignals(),
            new ProtectedCache(new EphemeralDataProtectionProvider()), changes);
        var systemJobs = new PostgresJobSystemStore(dbFactory, options, changes);
        var jobs = new PostgresAgentOrchestrator(queue,
            [JobHandlerRegistration.For<DashboardJobPayload>(JobKind.AnalyzeDashboard, replaySafe: true)]);
        var alicesJob = await jobs.QueueAsync(ownerA, new TabWorkRequest("same-request", "test", "Alice's job"));
        Assert.Empty(await jobs.GetAllAsync(ownerB));
        Assert.Null(await jobs.GetByIdAsync(ownerB, alicesJob.Id));
        Assert.False(await jobs.CancelAsync(ownerB, alicesJob.Id));
        var bobsJob = await jobs.QueueAsync(ownerB, new TabWorkRequest("same-request", "test", "Bob's job"));
        Assert.NotEqual(alicesJob.Id, bobsJob.Id);
        Assert.Equal("Alice's job", Assert.Single(await jobs.GetAllAsync(ownerA)).Title);
        Assert.Equal("Bob's job", Assert.Single(await jobs.GetAllAsync(ownerB)).Title);

        var claim = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
        Assert.Equal(alicesJob.Id, claim.Id.ToString());
        Assert.True(await queue.FinishAsync(claim, WorkItemStatus.Failed, "Synthetic failure.", null, null, TimeSpan.Zero, default));
        Assert.Null(await jobs.RetryAsync(ownerB, alicesJob.Id));
        Assert.NotNull(await jobs.RetryAsync(ownerA, alicesJob.Id));
    }

    private static string WithRedactedOperationId(string response, string operationId) =>
        response.Replace(operationId, "(operation)", StringComparison.Ordinal);
}
