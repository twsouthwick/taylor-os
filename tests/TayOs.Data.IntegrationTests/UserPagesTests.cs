using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Pages;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class UserPagesTests(PostgresFixture postgres)
{
    private static readonly PageLayout Layout = new([new PageRow([new PageColumn(["sample-block"])])]);

    [PostgresFact]
    public async Task ConcurrentCreatesRespectTheOwnerLimitAndEachOwnerSeesOnlyTheirOwnPages()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        await using var services = UserServices(database);
        await using var alice = await OpenAsync(services, factory, "alice");
        await using var otherScope = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(alice.Id, default);
        await using var bob = await OpenAsync(services, factory, "bob");
        for (var i = 0; i < IUserPages.MaxPages - 1; i++)
            await alice.Pages.CreateAsync($"Page {i + 1}", "page", "grid", Layout, default);
        var bobChanged = bob.Changes.Watch(IUserPages.Changed);

        // Act
        var results = await Task.WhenAll(new[] { alice, otherScope }.Select(user =>
            Record.ExceptionAsync(() => user.Pages.CreateAsync("Last slot", "page", "focus", PageLayout.Empty, default))));

        // Assert
        Assert.Single(results, result => result is null);
        Assert.IsType<InvalidOperationException>(Assert.Single(results, result => result is not null));
        var pages = await alice.Pages.ListAsync(default);
        Assert.Equal(Enumerable.Range(0, IUserPages.MaxPages), pages.Select(page => page.Order));
        Assert.Equal(Layout, await alice.PageLayouts.GetAsync(pages[0].Id, default));
        Assert.Empty(await bob.Pages.ListAsync(default));
        Assert.Null(await bob.Pages.GetAsync(pages[0].Id, default));
        Assert.Null(await bob.PageLayouts.GetAsync(pages[0].Id, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => bob.Pages.UpdateAsync(pages[0].Id, "Not mine", "page", "grid", 0, false, default));
        await bob.Pages.DeleteAsync(pages[0].Id, default);
        Assert.Equal(IUserPages.MaxPages, (await alice.Pages.ListAsync(default)).Count);
        Assert.False(bobChanged.HasChanged);
        Assert.Equal(0, (await bob.Pages.CreateAsync("Bob's page", "grid", "grid", Layout, default)).Order);
    }

    [PostgresFact]
    public async Task UpgradeLeavesPreviouslySavedLayoutsInPlaceAndDoesNotSeedCustomPages()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await using (var db = factory.CreateDbContext())
        {
            var previous = db.GetService<IMigrator>().GenerateScript(toMigration: "20261229071801_AddPageLayouts");
            await db.Database.ExecuteSqlRawAsync(previous);
        }
        await using var services = UserServices(database);
        await using var user = await OpenAsync(services, factory, "existing-owner");
        await using (var db = factory.CreateDbContext())
        {
            db.SetOwner(user.Id);
            db.PageLayouts.Add(new PageLayoutRecord { OwnerId = user.Id, PageId = "legacy-page", Layout = Layout.ToJson() });
            await db.SaveChangesAsync();
        }

        // Act
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);

        // Assert
        await using var migrated = factory.CreateDbContext();
        Assert.Empty(await migrated.Database.GetPendingMigrationsAsync());
        Assert.False(migrated.Database.HasPendingModelChanges());
        Assert.Empty(await user.Pages.ListAsync(default));
        Assert.Equal(Layout, await user.PageLayouts.GetAsync("legacy-page", default));
    }

    private static readonly PageTemplate Today = new("today", "Today", "clock", "grid") { IsStarter = true };
    private static readonly PageTemplate Newspaper = new("newspaper", "Newspaper", "paper", "newspaper") { IsStarter = true, Layout = Layout };
    private static readonly PageTemplate Later = new("later", "Later", "star", "focus");

    [PostgresFact]
    public async Task UpgradeMovesSavedTodayAndNewspaperLayoutsIntoStarterPagesEvenAtThePageCap()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await using (var db = factory.CreateDbContext())
        {
            var previous = db.GetService<IMigrator>().GenerateScript(toMigration: "20261229103234_AddCustomPages");
            await db.Database.ExecuteSqlRawAsync(previous);
        }
        await using var services = UserServices(database, Today, Newspaper, Later);
        var owner = await new AppUserStore(factory, services.GetRequiredService<TimeProvider>())
            .ResolveAsync("https://login.example.test", "existing-owner", null, default);
        var today = new PageLayout([new PageRow([new PageColumn(["today-now-next"])])]);
        await using (var db = factory.CreateDbContext())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO page_layouts ("OwnerId", "PageId", "Layout") VALUES ({owner}, 'today', {today.ToJson()}::jsonb);
                INSERT INTO page_layouts ("OwnerId", "PageId", "Layout") VALUES ({owner}, 'newspaper', {PageLayout.Empty.ToJson()}::jsonb);
                INSERT INTO custom_pages ("OwnerId", "Id", "Title", "IconId", "LayoutStyleId", "Order", "IsHidden")
                SELECT {owner}, 'mine' || n, 'Mine ' || n, 'star', 'focus', n, false FROM generate_series(0, 19) AS n;
                """);
        }

        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        await using var user = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);

        // Act
        var pages = await user.Pages.ListAsync(default);

        // Assert
        // An owner already at the page cap still gets the starters, so their saved layouts stay reachable.
        Assert.Equal(IUserPages.MaxPages + 2, pages.Count);
        Assert.Equal(new CustomPage("today", "Today", "clock", "grid", 0, false, today) { TemplateId = "today" }, pages[0]);
        Assert.Equal(new CustomPage("newspaper", "Newspaper", "paper", "newspaper", 1, false, PageLayout.Empty) { TemplateId = "newspaper" },
            pages[1]);
        Assert.Equal(new CustomPage("mine0", "Mine 0", "star", "focus", 2, false, PageLayout.Empty), pages[2]);
        Assert.Equal(today, await user.PageLayouts.GetAsync("today", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => user.Pages.CreateAsync("One more", "page", "grid", Layout, default));
    }

    [PostgresFact]
    public async Task TwoSessionsOpeningTogetherCopyEachStarterInOnceAndPublishNothing()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        await using var services = UserServices(database, Today, Newspaper, Later);
        var owner = await new AppUserStore(factory, services.GetRequiredService<TimeProvider>())
            .ResolveAsync("https://login.example.test", "new-owner", null, default);
        await using var first = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);
        await using var second = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);
        var seeded = first.Changes.Watch(IUserPages.Changed);

        // Act
        var lists = await Task.WhenAll(first.Pages.ListAsync(default), second.Pages.ListAsync(default));

        // Assert
        // Seeding happens inside the read, so it doesn't publish a change that would make a dashboard read again.
        Assert.False(seeded.HasChanged);
        Assert.All(lists, list => Assert.Equal(["today", "newspaper"], list.Select(page => page.Id)));
        Assert.Equal([PageLayout.Empty, Layout], lists[0].Select(page => page.Layout));
        Assert.Null(await first.PageLayouts.GetAsync("newspaper", default));
        await using var db = factory.CreateDbContext();
        db.SetOwner(owner);
        Assert.Equal(1, await db.CustomPageSeeds.CountAsync());
    }

    private static ServiceProvider UserServices(PostgresTestDatabase database, params PageTemplate[] templates)
    {
        var builder = Host.CreateApplicationBuilder();
        var services = builder.Services;
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddTaylorOsExecutionScopes();
        services.AddTaylorOsPostgres(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:taylordb"] = database.ConnectionString }).Build(), isDevelopment: true);
        services.AddTayOsUserHost();
        builder.TayOs.AddUserPages();
        foreach (var template in templates)
            builder.TayOs.AddPageTemplate(template);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<IOpenTayOsUser> OpenAsync(IServiceProvider services, IDbContextFactory<TayOsDbContext> factory, string subject)
    {
        var owner = await new AppUserStore(factory, services.GetRequiredService<TimeProvider>())
            .ResolveAsync("https://login.example.test", subject, null, default);
        return await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);
    }
}
