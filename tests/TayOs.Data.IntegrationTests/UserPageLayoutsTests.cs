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
    public async Task UpgradeAddsLayoutStorageWithoutBackfillingExistingOwners()
    {
        // Arrange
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

        // Act
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);

        // Assert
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
        builder.TayOs.AddUserPages();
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
