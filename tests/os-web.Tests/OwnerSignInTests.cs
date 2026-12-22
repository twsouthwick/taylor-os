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
        await using var database = await postgres.CreateAppMigratedAsync();
        var dbFactory = database.CreateContextFactory();
        var scopedFactory = new OwnerContexts(dbFactory);

        var users = new AppUserStore(dbFactory, TimeProvider.System);
        const string issuer = "https://login.example.test/first-tenant";
        const string subject = "first-user";
        const string email = "shared@example.test";
        var concurrentSignIns = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => users.ResolveAsync(issuer, subject, email, CancellationToken.None)));
        var ownerA = Assert.Single(concurrentSignIns.Distinct());
        var ownerB = await users.ResolveAsync(issuer, "FIRST-USER", email, CancellationToken.None);
        var differentIssuer = await users.ResolveAsync("https://login.example.test/other-tenant", subject, email, CancellationToken.None);
        Assert.Equal(3, new[] { ownerA, ownerB, differentIssuer }.Distinct().Count());
        Assert.Equal(ownerA, await users.ResolveAsync(issuer, subject, "changed@example.test", CancellationToken.None));

        await using var owned = scopedFactory.CreateDbContext(ownerA);
        Assert.Equal(ownerA, (await owned.AppUsers.SingleAsync()).OwnerId);
        Assert.Null(await owned.AppUsers.SingleOrDefaultAsync(user => user.OwnerId == ownerB));
    }

    [PostgresFact]
    public async Task JobsRejectGuessedIdsAcrossOwners()
    {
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
        var cache = new ProtectedJobData(new EphemeralDataProtectionProvider());
        var system = new CurrentUserScope();
        system.MarkSystem();
        var systemJobs = new PostgresJobSystemStore(new SystemDbContextFactory(system, dbFactory), options, changes, signals, cache);
        var jobs = JobsFor(ownerA);
        var otherJobs = JobsFor(ownerB);

        PostgresAgentOrchestrator JobsFor(Guid owner)
        {
            var user = new TestCurrentUser(owner);
            return new(new PostgresJobQueue(new UserDbContextFactory(user, scopedFactory.Factory), user, signals, cache, changes,
                registrations: TestJobRegistrations.Platform),
                [JobRegistration.For<DashboardJobPayload>(JobKind.AnalyzeDashboard, replaySafe: true)]);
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
}
