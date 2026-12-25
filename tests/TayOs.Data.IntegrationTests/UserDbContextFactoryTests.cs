using System.Security.Claims;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class UserDbContextFactoryTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task OperationsInOneScopeOpenFreshContextsAndStampTheUsersRows()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        await using var services = CreateServices(database);
        var (alice, bob) = await CreateOwnersAsync(services);
        await using var aliceScope = services.CreateAsyncScope();
        await using var bobScope = services.CreateAsyncScope();
        var aliceFactory = aliceScope.ServiceProvider.GetRequiredService<IUserDbContextFactory>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => aliceFactory.CreateDbContextAsync());
        Assert.Null(aliceScope.ServiceProvider.GetService<TayOsDbContext>());
        Bind(aliceScope.ServiceProvider, alice);
        Bind(bobScope.ServiceProvider, bob);

        var id = Guid.NewGuid().ToString("N");
        await using var first = await aliceFactory.CreatePlatformDbContextAsync();
        var connection = new AccountConnection { Alias = id, DisplayName = "Alice's account", CreatedAtUtc = DateTimeOffset.UnixEpoch };
        first.AccountConnections.Add(connection);
        await first.SaveChangesAsync();
        Assert.Equal(alice, connection.OwnerId);

        await using var other = await bobScope.ServiceProvider.GetRequiredService<IUserDbContextFactory>().CreatePlatformDbContextAsync();
        Assert.Empty(await other.AccountConnections.ToListAsync());
        other.AccountConnections.Add(new AccountConnection { Alias = id, DisplayName = "Bob's account", CreatedAtUtc = DateTimeOffset.UnixEpoch });
        other.SaveChanges();
        Assert.Equal(bob, (await other.AccountConnections.SingleAsync()).OwnerId);

        await using var second = await aliceFactory.CreatePlatformDbContextAsync();
        Assert.NotSame(first, second);
        Assert.Equal("Alice's account", (await second.AccountConnections.SingleAsync()).DisplayName);
        Assert.Equal(alice, (await second.AppUsers.SingleAsync()).OwnerId);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedUpdatesAndDeletesCannotAffectAnotherUsersJob(bool delete)
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        await using var services = CreateServices(database);
        var (alice, bob) = await CreateOwnersAsync(services);
        await using var aliceScope = services.CreateAsyncScope();
        await using var bobScope = services.CreateAsyncScope();
        Bind(aliceScope.ServiceProvider, alice);
        Bind(bobScope.ServiceProvider, bob);
        var bobFactory = bobScope.ServiceProvider.GetRequiredService<IUserDbContextFactory>();

        var job = new Job
        {
            Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), Kind = JobKind.AnalyzeDashboard, Status = WorkItemStatus.Queued,
            Lane = "dashboard", IdempotencyKey = "synthetic", Payload = "{}", Message = "Original.",
            CreatedAt = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, AvailableAt = DateTimeOffset.UnixEpoch
        };
        await using (var bobDb = await bobFactory.CreatePlatformDbContextAsync())
        {
            bobDb.Jobs.Add(job);
            await bobDb.SaveChangesAsync();
        }

        await using var aliceDb = await aliceScope.ServiceProvider.GetRequiredService<IUserDbContextFactory>().CreatePlatformDbContextAsync();
        var detached = new Job { Id = job.Id, OwnerId = alice };
        if (delete)
        {
            aliceDb.Jobs.Remove(detached);
        }
        else
        {
            aliceDb.Jobs.Attach(detached);
            aliceDb.Entry(detached).Property(row => row.Message).CurrentValue = "Changed.";
        }

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => aliceDb.SaveChangesAsync());
        await using var verify = await bobFactory.CreatePlatformDbContextAsync();
        Assert.Equal("Original.", (await verify.Jobs.SingleAsync()).Message);
    }

    [PostgresFact]
    public async Task SystemScopeHasNoUserButCanResolveSignInAndStoreSharedKeys()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        await using var services = CreateServices(database);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await using var system = await scopes.CreateSystemScopeAsync();
        var users = system.ServiceProvider.GetRequiredService<AppUserStore>();
        var owner = await users.ResolveAsync("https://login.example.test", "alice", null, default);

        Assert.Equal(owner, await users.ResolveAsync("https://login.example.test", "alice", null, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => system.ServiceProvider.GetRequiredService<IUserDbContextFactory>().CreateDbContextAsync());

        var keys = new DatabaseXmlRepository(scopes);
        var element = new XElement("key", new XAttribute("id", "synthetic"));
        keys.StoreElement(element, "test-key");
        keys.StoreElement(new XElement("key", new XAttribute("id", "duplicate")), "test-key");
        Assert.True(XNode.DeepEquals(element, Assert.Single(keys.GetAllElements())));

        await using var user = services.CreateAsyncScope();
        Bind(user.ServiceProvider, owner);
        await using var db = await user.ServiceProvider.GetRequiredService<IUserDbContextFactory>().CreatePlatformDbContextAsync();
        Assert.Empty(await db.DataProtectionKeys.ToListAsync());
    }

    [PostgresFact]
    public async Task OpenedUsersReadAndWriteOnlyTheirOwnersData()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        await using var services = CreateServices(database);
        var (alice, bob) = await CreateOwnersAsync(services);
        await using var aliceUser = await services.GetRequiredService<TayOsUsers>().OpenAsync(Identity(alice));
        await using var bobUser = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(bob);

        var id = Guid.NewGuid().ToString("N");
        await using (var db = await aliceUser.Data.CreatePlatformDbContextAsync())
        {
            var connection = new AccountConnection { Alias = id, DisplayName = "Alice's account", CreatedAtUtc = DateTimeOffset.UnixEpoch };
            db.AccountConnections.Add(connection);
            await db.SaveChangesAsync();
            Assert.Equal(alice, connection.OwnerId);
        }

        await using var bobDb = await bobUser.Data.CreatePlatformDbContextAsync();
        Assert.Empty(await bobDb.AccountConnections.ToListAsync());
        Assert.Equal(bob, (await bobDb.AppUsers.SingleAsync()).OwnerId);
        await using var aliceDb = await aliceUser.Data.CreatePlatformDbContextAsync();
        Assert.Equal("Alice's account", (await aliceDb.AccountConnections.SingleAsync()).DisplayName);
    }

    private static ServiceProvider CreateServices(PostgresTestDatabase database)
    {
        var builder = Host.CreateApplicationBuilder();
        var services = builder.Services;
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AppUserStore>();
        services.AddTaylorOsExecutionScopes();
        services.AddTaylorOsPostgres(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:taylordb"] = database.ConnectionString }).Build(), isDevelopment: true);
        builder.TayOs.AddSystemDbContextFactory().AddJobs();
        services.AddOwnerChanges();
        services.AddTayOsUserHost();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<(Guid Alice, Guid Bob)> CreateOwnersAsync(IServiceProvider services)
    {
        await using var system = await services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var users = system.ServiceProvider.GetRequiredService<AppUserStore>();
        return (await users.ResolveAsync("https://login.example.test", "alice", null, default),
            await users.ResolveAsync("https://login.example.test", "bob", null, default));
    }

    private static void Bind(IServiceProvider services, Guid owner) =>
        services.GetRequiredService<CurrentUserScope>().Bind(Identity(owner));

    private static TayOsUser Identity(Guid owner) => TayOsUser.FromAuthenticatedPrincipal(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(TayOsUser.OwnerClaimType, owner.ToString())], "test")))!;
}
