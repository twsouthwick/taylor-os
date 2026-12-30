using Microsoft.EntityFrameworkCore;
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

    private static readonly PageTemplate Today = new("today", "Today", "clock", "grid") { IsStarter = true };
    private static readonly PageTemplate Newspaper = new("newspaper", "Newspaper", "paper", "newspaper") { IsStarter = true, Layout = Layout };
    private static readonly PageTemplate Later = new("later", "Later", "star", "focus");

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
