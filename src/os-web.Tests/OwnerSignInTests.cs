using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

public sealed class OwnerSignInTests
{
    [Fact]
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

        var jobs = new InMemoryAgentOrchestratorService(new DemoCopilotTaskRunner());
        Assert.Empty(await jobs.GetAllAsync(ownerA));
        await jobs.QueueAsync(ownerA, new TabWorkRequest("guessed-job", "test", "Alice's job"));
        Assert.Null(await jobs.GetByIdAsync(ownerB, "guessed-job"));
        Assert.Empty(await jobs.GetAllAsync(ownerB));
        await jobs.QueueAsync(ownerB, new TabWorkRequest("guessed-job", "test", "Bob's job"));
        Assert.Equal("Alice's job", (await jobs.GetByIdAsync(ownerA, "guessed-job"))?.Title);
        Assert.Equal("Bob's job", (await jobs.GetByIdAsync(ownerB, "guessed-job"))?.Title);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => jobs.GetAllAsync(Guid.Empty));
    }

    [Fact]
    public void OwnerClaimRequiresAnAuthenticatedUnambiguousIdentity()
    {
        var claim = new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString());
        Assert.Null(OwnerIdentity.GetOwnerId(new ClaimsPrincipal(new ClaimsIdentity([claim]))));
        Assert.Null(OwnerIdentity.GetOwnerId(new ClaimsPrincipal(new ClaimsIdentity([claim, claim], "Test"))));
        Assert.Equal(Guid.Parse(claim.Value), OwnerIdentity.GetOwnerId(new ClaimsPrincipal(new ClaimsIdentity([claim], "Test"))));
    }

    private static string WithRedactedOperationId(string response, string operationId) =>
        response.Replace(operationId, "(operation)", StringComparison.Ordinal);
}
