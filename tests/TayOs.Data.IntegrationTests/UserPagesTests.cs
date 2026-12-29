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
    public async Task PagesAndLayoutsAreIsolatedAndNotifyTheOwnerAfterCommit()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        await using var services = UserServices(database);
        await using var alice = await OpenAsync(services, factory, "alice");
        await using var bob = await OpenAsync(services, factory, "bob");
        var aliceChanged = alice.Changes.Watch(IUserPages.Changed);
        var bobChanged = bob.Changes.Watch(IUserPages.Changed);
        string? layoutAtNotification = null;
        using var watch = aliceChanged.RegisterChangeCallback(_ =>
        {
            using var db = factory.CreateDbContext();
            db.SetOwner(alice.Id);
            layoutAtNotification = db.PageLayouts.Single().Layout;
        }, null);

        var first = await alice.Pages.CreateAsync("  My workspace  ", "star", "dashboard", Layout, default);

        Assert.Equal("My workspace", first.Title);
        Assert.True(aliceChanged.HasChanged);
        Assert.True(PageLayout.TryParse(layoutAtNotification, out var committed));
        Assert.Equal(Layout, committed);
        Assert.False(bobChanged.HasChanged);
        Assert.Equal(first, await alice.Pages.GetAsync(first.Id, default));
        Assert.Equal(Layout, await alice.PageLayouts.GetAsync(first.Id, default));
        Assert.Empty(await bob.Pages.ListAsync(default));
        Assert.Null(await bob.Pages.GetAsync(first.Id, default));
        Assert.Null(await bob.PageLayouts.GetAsync(first.Id, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => bob.Pages.UpdateAsync(first.Id, "Not mine", "page", "grid", 0, false, default));
        await bob.Pages.DeleteAsync(first.Id, default);
        Assert.False(bobChanged.HasChanged);

        // The same block can appear on each of the owner's pages.
        var second = await alice.Pages.CreateAsync("Another workspace", "page", "grid", Layout, default);
        var reordered = alice.Changes.Watch(IUserPages.Changed);
        await alice.Pages.UpdateAsync(first.Id, "Renamed", "paper", "newspaper", 1, true, default);
        Assert.True(reordered.HasChanged);
        Assert.Collection(await alice.Pages.ListAsync(default),
            page => Assert.Equal(second with { Order = 0 }, page),
            page => Assert.Equal(first with { Title = "Renamed", IconId = "paper", LayoutStyleId = "newspaper", Order = 1, IsHidden = true }, page));

        var noChange = alice.Changes.Watch(IUserPages.Changed);
        await alice.Pages.UpdateAsync(first.Id, "Renamed", "paper", "newspaper", 1, true, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            alice.Pages.UpdateAsync(second.Id, second.Title, second.IconId, second.LayoutStyleId, 0, true, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => alice.Pages.DeleteAsync(second.Id, default));
        Assert.False(noChange.HasChanged);

        var firstLayoutChanged = alice.Changes.Watch(IUserPageLayouts.Changed(first.Id));
        await alice.PageLayouts.SaveAsync(first.Id, PageLayout.Empty, default);
        Assert.True(noChange.HasChanged);
        Assert.True(firstLayoutChanged.HasChanged);
        Assert.Equal(PageLayout.Empty, (await alice.Pages.GetAsync(first.Id, default))!.Layout);

        var deleted = alice.Changes.Watch(IUserPages.Changed);
        var layoutDeleted = alice.Changes.Watch(IUserPageLayouts.Changed(first.Id));
        await alice.Pages.DeleteAsync(first.Id, default);
        Assert.True(deleted.HasChanged);
        Assert.True(layoutDeleted.HasChanged);
        Assert.Null(await alice.PageLayouts.GetAsync(first.Id, default));
        Assert.Equal(second with { Order = 0 }, Assert.Single(await alice.Pages.ListAsync(default)));
        Assert.False(bobChanged.HasChanged);
    }

    [PostgresFact]
    public async Task InvalidMetadataDoesNotWriteAndConcurrentCreatesRespectTheOwnerLimit()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await PostgresTestDatabase.ApplyMigrationsAsync(factory);
        await using var services = UserServices(database);
        await using var alice = await OpenAsync(services, factory, "alice");
        await using var otherScope = await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(alice.Id, default);
        await using var bob = await OpenAsync(services, factory, "bob");
        var changed = alice.Changes.Watch(IUserPages.Changed);

        foreach (var title in new[] { "  ", "Two\nlines", new string('a', IUserPages.MaxTitleLength + 1) })
            await Assert.ThrowsAsync<ArgumentException>("title", () => alice.Pages.CreateAsync(title, "page", "grid", Layout, default));
        await Assert.ThrowsAsync<ArgumentException>("iconId", () => alice.Pages.CreateAsync("A page", "<svg>", "grid", Layout, default));
        await Assert.ThrowsAsync<ArgumentException>("layoutStyleId", () =>
            alice.Pages.CreateAsync("A page", "page", "grid unexpected-class", Layout, default));
        Assert.Empty(await alice.Pages.ListAsync(default));
        Assert.False(changed.HasChanged);

        for (var i = 0; i < IUserPages.MaxPages - 1; i++)
            await alice.Pages.CreateAsync($"Page {i + 1}", "page", "grid", Layout, default);
        var results = await Task.WhenAll(new[] { alice, otherScope }.Select(user =>
            Record.ExceptionAsync(() => user.Pages.CreateAsync("Last slot", "page", "focus", PageLayout.Empty, default))));
        Assert.Single(results, result => result is null);
        Assert.IsType<InvalidOperationException>(Assert.Single(results, result => result is not null));
        Assert.Equal(Enumerable.Range(0, IUserPages.MaxPages), (await alice.Pages.ListAsync(default)).Select(page => page.Order));
        Assert.Equal(0, (await bob.Pages.CreateAsync("Bob's page", "grid", "grid", Layout, default)).Order);
    }

    [PostgresFact]
    public async Task UpgradeLeavesPreviouslySavedLayoutsInPlaceAndDoesNotSeedCustomPages()
    {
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

        await PostgresTestDatabase.ApplyMigrationsAsync(factory);

        await using var migrated = factory.CreateDbContext();
        Assert.Empty(await migrated.Database.GetPendingMigrationsAsync());
        Assert.False(migrated.Database.HasPendingModelChanges());
        Assert.Empty(await user.Pages.ListAsync(default));
        Assert.Equal(Layout, await user.PageLayouts.GetAsync("legacy-page", default));
    }

    private static ServiceProvider UserServices(PostgresTestDatabase database)
    {
        var builder = Host.CreateApplicationBuilder();
        var services = builder.Services;
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddTaylorOsExecutionScopes();
        services.AddTaylorOsPostgres(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:taylordb"] = database.ConnectionString }).Build(), isDevelopment: true);
        services.AddTayOsUserHost();
        builder.TayOs.AddUserPageLayouts().AddUserPages();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<IOpenTayOsUser> OpenAsync(IServiceProvider services, IDbContextFactory<TayOsDbContext> factory, string subject)
    {
        var owner = await new AppUserStore(factory, services.GetRequiredService<TimeProvider>())
            .ResolveAsync("https://login.example.test", subject, null, default);
        return await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);
    }
}
