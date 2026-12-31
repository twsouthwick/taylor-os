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
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        await using var services = CreateServices(database);
        var (alice, bob) = await CreateOwnersAsync(services);
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var first = await aliceScope.Data.CreatePlatformDbContextAsync();
        var connection = new AccountConnection
        {
            Alias = Guid.NewGuid().ToString("N"), DisplayName = "Alice's account", CreatedAtUtc = DateTimeOffset.UnixEpoch
        };
        first.AccountConnections.Add(connection);
        await first.SaveChangesAsync();
        await using var bobScope = await services.OpenUserAsync(bob);
        await using var bobDb = await bobScope.Data.CreatePlatformDbContextAsync();
        var bobBeforeSave = await bobDb.AccountConnections.ToListAsync();
        bobDb.AccountConnections.Add(new AccountConnection
        {
            Alias = connection.Alias, DisplayName = "Bob's account", CreatedAtUtc = DateTimeOffset.UnixEpoch
        });
        await bobDb.SaveChangesAsync();

        // Act
        await using var second = await aliceScope.Data.CreatePlatformDbContextAsync();

        // Assert
        Assert.Null(aliceScope.ServiceProvider.GetService<TayOsDbContext>());
        Assert.NotSame(first, second);
        Assert.Equal(alice, connection.OwnerId);
        Assert.Empty(bobBeforeSave);
        Assert.Equal(bob, (await bobDb.AccountConnections.SingleAsync()).OwnerId);
        Assert.Equal("Alice's account", (await second.AccountConnections.SingleAsync()).DisplayName);
        Assert.Equal(alice, (await second.AppUsers.SingleAsync()).OwnerId);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetachedUpdatesAndDeletesCannotAffectAnotherUsersJob(bool delete)
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        await using var services = CreateServices(database);
        var (alice, bob) = await CreateOwnersAsync(services);
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var bobScope = await services.OpenUserAsync(bob);
        var bobFactory = bobScope.Data;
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
        await using var aliceDb = await aliceScope.Data.CreatePlatformDbContextAsync();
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

        // Act
        var error = await Record.ExceptionAsync(() => aliceDb.SaveChangesAsync());

        // Assert
        Assert.IsType<DbUpdateConcurrencyException>(error);
        await using var verify = await bobFactory.CreatePlatformDbContextAsync();
        Assert.Equal("Original.", (await verify.Jobs.SingleAsync()).Message);
    }

    [PostgresFact]
    public async Task SystemScopeHasNoUserButResolvesTheSameSignInAgain()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        await using var services = CreateServices(database);
        await using var system = await services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var users = system.ServiceProvider.GetRequiredService<AppUserStore>();
        var owner = await users.ResolveAsync("https://login.example.test", "alice", null, default);

        // Act
        var again = await users.ResolveAsync("https://login.example.test", "alice", null, default);

        // Assert
        Assert.Equal(owner, again);
        Assert.Null(system.ServiceProvider.GetService<IUserDbContextFactory>());
    }

    [PostgresFact]
    public async Task SharedKeysKeepTheFirstEntryPerIdAndAreHiddenFromUsers()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        await using var services = CreateServices(database);
        var (owner, _) = await CreateOwnersAsync(services);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var keys = new DatabaseXmlRepository(scopes);
        var element = new XElement("key", new XAttribute("id", "synthetic"));
        keys.StoreElement(element, "test-key");
        keys.StoreElement(new XElement("key", new XAttribute("id", "duplicate")), "test-key");
        var imageKeys = new ImageHandleKeyStore(scopes);
        var imageKeysAdded = new[]
        {
            await imageKeys.TryAddAsync(new() { Id = 701, CreatedAtUtc = DateTimeOffset.UnixEpoch, ProtectedKey = [1] }, default),
            await imageKeys.TryAddAsync(new() { Id = 701, CreatedAtUtc = DateTimeOffset.UnixEpoch, ProtectedKey = [2] }, default),
            await imageKeys.TryAddAsync(new() { Id = 702, CreatedAtUtc = DateTimeOffset.UnixEpoch, ProtectedKey = [3] }, default),
        };

        // Act
        await imageKeys.PruneAsync(702, default);

        // Assert
        Assert.True(XNode.DeepEquals(element, Assert.Single(keys.GetAllElements())));
        Assert.Equal([true, false, true], imageKeysAdded);
        Assert.Equal([3], Assert.Single(await imageKeys.ReadAsync(0, default)).ProtectedKey);
        await using var user = await services.OpenUserAsync(owner);
        await using var db = await user.Data.CreatePlatformDbContextAsync();
        Assert.Empty(await db.DataProtectionKeys.ToListAsync());
        Assert.Empty(await db.ImageHandleKeys.ToListAsync());
    }

    [PostgresFact]
    public async Task OpenedUsersReadAndWriteOnlyTheirOwnersData()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync();
        await using var services = CreateServices(database);
        var (alice, bob) = await CreateOwnersAsync(services);
        await using var aliceUser = await services.GetRequiredService<TayOsUsers>().OpenAsync(Identity(alice));
        await using var bobUser = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(bob);
        await using var db = await aliceUser.Data.CreatePlatformDbContextAsync();
        var connection = new AccountConnection
        {
            Alias = Guid.NewGuid().ToString("N"), DisplayName = "Alice's account", CreatedAtUtc = DateTimeOffset.UnixEpoch
        };
        db.AccountConnections.Add(connection);

        // Act
        await db.SaveChangesAsync();

        // Assert
        Assert.Equal(alice, connection.OwnerId);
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

    private static TayOsUser Identity(Guid owner) => TayOsUser.FromAuthenticatedPrincipal(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(TayOsUser.OwnerClaimType, owner.ToString())], "test")))!;
}
