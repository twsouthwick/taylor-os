using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
    public async Task SignInMapsOnlyIssuerAndSubjectToOwners()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        var dbFactory = database.CreateContextFactory();
        var scopedFactory = new OwnerContexts(dbFactory);

        var users = new AppUserStore(dbFactory, TimeProvider.System);
        const string issuer = "https://login.example.test/first-tenant";
        const string subject = "first-user";
        const string email = "shared@example.test";

        // Act
        var concurrentSignIns = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => users.ResolveAsync(issuer, subject, email, CancellationToken.None)));
        var ownerA = concurrentSignIns[0];
        var ownerB = await users.ResolveAsync(issuer, "FIRST-USER", email, CancellationToken.None);
        var differentIssuer = await users.ResolveAsync("https://login.example.test/other-tenant", subject, email, CancellationToken.None);
        var changedEmail = await users.ResolveAsync(issuer, subject, "changed@example.test", CancellationToken.None);
        await using var owned = scopedFactory.CreateDbContext(ownerA);
        var visibleOwner = await owned.AppUsers.SingleAsync();
        var hiddenOwner = await owned.AppUsers.SingleOrDefaultAsync(user => user.OwnerId == ownerB);

        // Assert
        Assert.Single(concurrentSignIns.Distinct());
        Assert.Equal(3, new[] { ownerA, ownerB, differentIssuer }.Distinct().Count());
        Assert.Equal(ownerA, changedEmail);
        Assert.Equal(ownerA, visibleOwner.OwnerId);
        Assert.Null(hiddenOwner);
    }

    [PostgresFact]
    public async Task JobsRejectGuessedIdsAcrossOwners()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var host = Host.CreateApplicationBuilder();
        host.TayOs.AddJobs();
        using var model = host.Services.BuildServiceProvider();
        var dbFactory = database.CreateContextFactory(model.GetServices<IDbModelBuilderPlugin>());
        await PostgresTestDatabase.ApplyMigrationsAsync(dbFactory, host.Services);

        var users = new AppUserStore(dbFactory, TimeProvider.System);
        const string issuer = "https://login.example.test";
        const string email = "shared@example.test";
        var ownerA = await users.ResolveAsync(issuer, "alice", email, CancellationToken.None);
        var ownerB = await users.ResolveAsync(issuer, "bob", email, CancellationToken.None);
        var scopedFactory = new OwnerContexts(dbFactory);
        var options = Options.Create(new JobRunnerOptions());
        var changes = new OwnerChanges(TimeProvider.System, NullLogger<OwnerChanges>.Instance);
        var signals = new JobSignals();
        using var cache = new ProtectedJobData(new EphemeralDataProtectionProvider());
        var systemJobs = new JobSystemStore(new SystemDbContextFactory(dbFactory), options, changes, signals, cache);
        var jobs = JobsFor(ownerA);
        var otherJobs = JobsFor(ownerB);

        AgentOrchestrator JobsFor(Guid owner)
        {
            var user = scopedFactory.User(owner);
            return new(user, new JobQueue(user, signals, cache, changes,
                registrations: TestJobRegistrations.Platform), cache,
                [JobRegistration.For<DashboardJobPayload>(JobKind.AnalyzeDashboard, replaySafe: true)]);
        }
        var alicesJob = await jobs.QueueAsync(new TabWorkRequest("same-request", "test", "Alice's job"));

        // Act
        var bobsInitialJobs = await otherJobs.GetAllAsync();
        var guessedJob = await otherJobs.GetByIdAsync(alicesJob.Id);
        var guessedCancel = await otherJobs.CancelAsync(alicesJob.Id);
        var bobsJob = await otherJobs.QueueAsync(new TabWorkRequest("same-request", "test", "Bob's job"));
        var alicesJobs = await jobs.GetAllAsync();
        var bobsJobs = await otherJobs.GetAllAsync();
        var claim = await systemJobs.ClaimAsync(default);
        var finished = claim is not null
            && await systemJobs.FinishAsync(claim, WorkItemStatus.Failed, "Synthetic failure.", null, null, TimeSpan.Zero, default);
        var guessedRetry = await otherJobs.RetryAsync(alicesJob.Id);
        var ownedRetry = await jobs.RetryAsync(alicesJob.Id);

        // Assert
        Assert.Empty(bobsInitialJobs);
        Assert.Null(guessedJob);
        Assert.False(guessedCancel);
        Assert.NotEqual(alicesJob.Id, bobsJob.Id);
        Assert.Equal("Alice's job", Assert.Single(alicesJobs).Title);
        Assert.Equal("Bob's job", Assert.Single(bobsJobs).Title);
        Assert.Equal(alicesJob.Id, Assert.IsType<JobSnapshot>(claim).Id.ToString());
        Assert.True(finished);
        Assert.Null(guessedRetry);
        Assert.NotNull(ownedRetry);
    }
}
