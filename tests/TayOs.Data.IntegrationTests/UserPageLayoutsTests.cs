using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class UserPageLayoutsTests(PostgresFixture postgres)
{
    private static readonly PageLayout Customized = new([
        new PageRow([new PageColumn(["inbox-digest"]), new PageColumn([]), new PageColumn(["tasks-today", "weather-today"])]),
    ]);

    [PostgresFact]
    public async Task LayoutsAreSavedPerOwnerAndPageAndPublishedAfterCommit()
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

        Assert.Null(await aliceUser.PageLayouts.GetAsync("today", default));

        await aliceUser.PageLayouts.SaveAsync("today", Customized, default);
        Assert.Equal(Customized, await aliceUser.PageLayouts.GetAsync("today", default));
        // Another page and another owner keep their defaults.
        Assert.Null(await aliceUser.PageLayouts.GetAsync("newspaper", default));
        Assert.Null(await bobUser.PageLayouts.GetAsync("today", default));
        Assert.Equal([(alice, IUserPageLayouts.Changed("today"), (PageLayout?)Customized)], published.Changes);

        // Saving the same layout again changes nothing and tells no one.
        await aliceUser.PageLayouts.SaveAsync("today", Customized, default);
        Assert.Single(published.Changes);

        var paper = new PageLayout([new PageRow([new PageColumn(["today-paper"])])]);
        await aliceUser.PageLayouts.SaveAsync("newspaper", paper, default);
        Assert.Equal(paper, await aliceUser.PageLayouts.GetAsync("newspaper", default));
        Assert.Equal(Customized, await aliceUser.PageLayouts.GetAsync("today", default));

        await aliceUser.PageLayouts.ResetAsync("today", default);
        Assert.Null(await aliceUser.PageLayouts.GetAsync("today", default));
        Assert.Equal(paper, await aliceUser.PageLayouts.GetAsync("newspaper", default));
        Assert.Equal((alice, IUserPageLayouts.Changed("today"), (PageLayout?)null), published.Changes[^1]);

        // Resetting a page without a saved layout tells no one.
        await aliceUser.PageLayouts.ResetAsync("today", default);
        Assert.Equal(3, published.Changes.Count);
        await Assert.ThrowsAsync<ArgumentException>(() => aliceUser.PageLayouts.SaveAsync("Today", paper, default));
    }

    [PostgresFact]
    public async Task UnreadableSavedLayoutReadsAsTheDefaultUntilReplaced()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        var alice = await new AppUserStore(factory, new FakeTimeProvider())
            .ResolveAsync("https://login.example.test", "alice", null, default);
        await using (var db = factory.CreateDbContext())
        {
            // A layout a later release wrote with a shape this one doesn't understand.
            var unreadable = """{"rows":[{"columns":[{"blocks":["a"],"width":2}]}]}""";
            await db.Database.ExecuteSqlAsync(
                $"""INSERT INTO page_layouts ("OwnerId", "PageId", "Layout") VALUES ({alice}, 'today', {unreadable}::jsonb)""");
        }
        await using var services = UserServices(database, new Published(factory));
        await using var user = await OpenAsync(services, alice);

        Assert.Null(await user.PageLayouts.GetAsync("today", default));
        await user.PageLayouts.SaveAsync("today", Customized, default);
        Assert.Equal(Customized, await user.PageLayouts.GetAsync("today", default));
    }

    [PostgresFact]
    public async Task UpgradeAddsLayoutStorageWithoutBackfillingExistingOwners()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await using (var db = factory.CreateDbContext())
        {
            // The schema the previous release shipped, before DatabaseMigrator upgrades it.
            var previous = db.GetService<IMigrator>().GenerateScript(toMigration: "20261228205959_PreservePausedAccounts");
            await db.Database.ExecuteSqlRawAsync(previous);
        }
        var alice = await new AppUserStore(factory, new FakeTimeProvider())
            .ResolveAsync("https://login.example.test", "alice", null, default);

        await PostgresTestDatabase.ApplyMigrationsAsync(factory);

        await using (var db = factory.CreateDbContext())
        {
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            Assert.False(db.Database.HasPendingModelChanges());
            Assert.Equal(0, await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM page_layouts""").SingleAsync());
        }
        await using var services = UserServices(database, new Published(factory));
        await using var user = await OpenAsync(services, alice);
        Assert.Null(await user.PageLayouts.GetAsync("today", default));
        await user.PageLayouts.SaveAsync("today", Customized, default);
        Assert.Equal(Customized, await user.PageLayouts.GetAsync("today", default));
    }

    private static ServiceProvider UserServices(PostgresTestDatabase database, Published published)
    {
        var builder = Host.CreateApplicationBuilder();
        var services = builder.Services;
        services.AddSingleton<IOwnerChangePublisher>(published);
        services.AddSingleton(TimeProvider.System);
        services.AddTaylorOsExecutionScopes();
        services.AddTaylorOsPostgres(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:taylordb"] = database.ConnectionString }).Build(), isDevelopment: true);
        services.AddOwnerChanges();
        services.AddTayOsUserHost();
        builder.TayOs.AddUserPageLayouts();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<IOpenTayOsUser> OpenAsync(IServiceProvider services, Guid owner) =>
        await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);

    /// <summary>Records each published change with the layout a fresh, unscoped read sees at that moment.</summary>
    private sealed class Published(IDbContextFactory<TayOsDbContext> factory) : IOwnerChangePublisher
    {
        public List<(Guid Owner, ChangeTopic Topic, PageLayout? Saved)> Changes { get; } = [];

        public void Publish(Guid ownerId, ChangeTopic topic)
        {
            using var db = factory.CreateDbContext();
            var saved = db.Database.SqlQuery<string?>(
                $"""SELECT "Layout"::text AS "Value" FROM page_layouts WHERE "OwnerId" = {ownerId} AND "PageId" = {topic.Alias}""")
                .SingleOrDefault();
            Changes.Add((ownerId, topic, PageLayout.TryParse(saved, out var layout) ? layout : null));
        }
    }
}
