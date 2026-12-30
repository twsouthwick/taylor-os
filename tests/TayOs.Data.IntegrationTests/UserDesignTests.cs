using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class UserDesignTests(PostgresFixture postgres)
{
    private static readonly DesignStyleCatalog Catalog = new([new("first", "First"), new("second", "Second")]);

    [PostgresFact]
    public async Task UpgradedProfilesKeepDesignAndPersistDisplayPreferencesOnlyForTheirOwner()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await using (var db = factory.CreateDbContext())
        {
            var previous = db.GetService<IMigrator>().GenerateScript(toMigration: "20261229214110_DropSetupResumeFlags");
            await db.Database.ExecuteSqlRawAsync(previous);
        }
        var owners = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await owners.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await owners.ResolveAsync("https://login.example.test", "bob", null, default);
        await using (var db = factory.CreateDbContext())
            await db.Database.ExecuteSqlAsync(
                $"""INSERT INTO dashboard_preferences ("OwnerId", "DesignStyle") VALUES ({alice}, 'second')""");
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        var published = new Published(factory);
        await using var services = UserServices(database, published);
        await using var aliceUser = await OpenAsync(services, alice);
        var prefs = aliceUser.Features.Get<IUserDisplayPreferences>()!;
        Assert.Equal(new DisplayPreferences("sage", null), await prefs.GetAsync(default));
        await prefs.SetThemeAsync("system", default);
        await prefs.SetTimeZoneAsync("Pacific/Auckland", default);
        Assert.Equal("Pacific/Auckland", (await prefs.GetAsync(default)).TimeZone?.Id);

        // Act
        await prefs.SetTimeZoneAsync(null, default);

        // Assert
        await using var reopened = await OpenAsync(services, alice);
        await using var bobUser = await OpenAsync(services, bob);
        Assert.Equal("second", (await reopened.Design.GetAsync(default)).Id);
        Assert.Equal(new DisplayPreferences("system", null), await reopened.Features.Get<IUserDisplayPreferences>()!.GetAsync(default));
        Assert.Equal(new DisplayPreferences("sage", null), await bobUser.Features.Get<IUserDisplayPreferences>()!.GetAsync(default));
        Assert.Equal(3, published.Changes.Count);
        Assert.All(published.Changes, change => Assert.Equal((alice, IUserDisplayPreferences.Changed, "second"), change));
    }

    [PostgresFact]
    public async Task AnUnrecognizedDisplayTimeZoneCannotReplaceTheSavedSelection()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        var alice = await new AppUserStore(factory, new FakeTimeProvider())
            .ResolveAsync("https://login.example.test", "alice", null, default);
        var published = new Published(factory);
        await using var services = UserServices(database, published);
        await using var user = await OpenAsync(services, alice);
        var prefs = user.Features.Get<IUserDisplayPreferences>()!;
        await prefs.SetTimeZoneAsync("Pacific/Auckland", default);

        // Act
        await Assert.ThrowsAsync<UnknownDisplayPreferenceException>(() => prefs.SetTimeZoneAsync("Not/AZone", default));

        // Assert
        Assert.Equal("Pacific/Auckland", (await prefs.GetAsync(default)).TimeZone?.Id);
        Assert.Single(published.Changes);
    }

    [PostgresFact]
    public async Task DesignStyleIsSavedPerOwnerAndPublishedAfterCommit()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var published = new Published(factory);
        await using var services = UserServices(database, published);
        await using var aliceUser = await OpenAsync(services, alice);
        await using var bobUser = await OpenAsync(services, bob);

        Assert.Equal(Catalog.Styles, aliceUser.Design.Styles);
        Assert.Equal("first", (await aliceUser.Design.GetAsync(default)).Id);

        await aliceUser.Design.SetAsync("second", default);
        Assert.Equal("second", (await aliceUser.Design.GetAsync(default)).Id);
        Assert.Equal("first", (await bobUser.Design.GetAsync(default)).Id);
        // The change was committed before the owner was told about it.
        Assert.Equal([(alice, IUserDesign.Changed, "second")], published.Changes);

        // Saving the same style again changes nothing and tells no one.
        await aliceUser.Design.SetAsync("second", default);
        Assert.Single(published.Changes);

        var rejected = await Assert.ThrowsAsync<UnknownDesignStyleException>(() => aliceUser.Design.SetAsync("unknown", default));
        Assert.Equal("unknown", rejected.StyleId);
        Assert.Equal("second", (await aliceUser.Design.GetAsync(default)).Id);
        Assert.Single(published.Changes);

        await aliceUser.Design.SetAsync("first", default);
        Assert.Equal("first", (await aliceUser.Design.GetAsync(default)).Id);
        Assert.Equal([alice, alice], published.Changes.Select(change => change.Owner));
    }

    [PostgresFact]
    public async Task UnrecognizedSavedStyleReadsAsTheDefault()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        var alice = await new AppUserStore(factory, new FakeTimeProvider())
            .ResolveAsync("https://login.example.test", "alice", null, default);
        await using (var db = factory.CreateDbContext())
        {
            // A style a later release no longer offers.
            await db.Database.ExecuteSqlAsync(
                $"""INSERT INTO dashboard_preferences ("OwnerId", "DesignStyle") VALUES ({alice}, 'retired')""");
        }
        await using var services = UserServices(database, new Published(factory));
        await using var user = await OpenAsync(services, alice);

        Assert.Equal("first", (await user.Design.GetAsync(default)).Id);
        await user.Design.SetAsync("second", default);
        Assert.Equal("second", (await user.Design.GetAsync(default)).Id);
    }

    [PostgresFact]
    public async Task UpgradeAddsDesignStorageWithoutBackfillingExistingOwners()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await using (var db = factory.CreateDbContext())
        {
            // The schema the previous release shipped, before DatabaseMigrator upgrades it.
            var previous = db.GetService<IMigrator>().GenerateScript(toMigration: "20261225201442_AddProviderOptIns");
            await db.Database.ExecuteSqlRawAsync(previous);
        }
        var alice = await new AppUserStore(factory, new FakeTimeProvider())
            .ResolveAsync("https://login.example.test", "alice", null, default);

        await PostgresTestDatabase.ApplyMigrationsAsync(factory);

        await using (var db = factory.CreateDbContext())
        {
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Equal(0, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM dashboard_preferences""").SingleAsync());
        }
        await using var services = UserServices(database, new Published(factory));
        await using var user = await OpenAsync(services, alice);
        Assert.Equal("first", (await user.Design.GetAsync(default)).Id);
        await user.Design.SetAsync("second", default);
        Assert.Equal("second", (await user.Design.GetAsync(default)).Id);
    }

    private static ServiceProvider UserServices(PostgresTestDatabase database, Published published)
    {
        var builder = Host.CreateApplicationBuilder();
        var services = builder.Services;
        services.AddSingleton<IOwnerChangePublisher>(published);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Catalog);
        services.AddTaylorOsExecutionScopes();
        services.AddTaylorOsPostgres(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:taylordb"] = database.ConnectionString }).Build(), isDevelopment: true);
        services.AddOwnerChanges();
        services.AddTayOsUserHost();
        builder.TayOs.AddUserDesign();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<IOpenTayOsUser> OpenAsync(IServiceProvider services, Guid owner) =>
        await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);

    /// <summary>Records each published change with the style a fresh, unscoped read sees at that moment.</summary>
    private sealed class Published(IDbContextFactory<TayOsDbContext> factory) : IOwnerChangePublisher
    {
        public List<(Guid Owner, ChangeTopic Topic, string? Saved)> Changes { get; } = [];

        public void Publish(Guid ownerId, ChangeTopic topic)
        {
            using var db = factory.CreateDbContext();
            var saved = db.Database.SqlQuery<string?>(
                $"""SELECT "DesignStyle" AS "Value" FROM dashboard_preferences WHERE "OwnerId" = {ownerId}""").SingleOrDefault();
            Changes.Add((ownerId, topic, saved));
        }
    }
}
