using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Mountains;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class SkiResortsTests(PostgresFixture postgres)
{
    private static readonly NewSkiResort Stevens =
        new("Stevens Pass", 47.74, -121.09, 1241, new("https://www.stevenspass.com/the-mountain/mountain-conditions"));
    private static readonly NewSkiResort Crystal = new("Crystal Mountain", 46.93, -121.47, null, null);

    [PostgresFact]
    public async Task ResortsPersistPrivatelyInTheOrderTheyWereAddedAndCanBeRenamedAndRemoved()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = await MigrateAsync(database);
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var published = new Published();
        await using var services = UserServices(database, published);
        await using var aliceUser = await OpenAsync(services, alice);
        await using var bobUser = await OpenAsync(services, bob);

        Assert.Equal(AddSkiResortResult.Added, (await aliceUser.SavedSkiResorts.AddAsync(Stevens with { Name = "  Stevens Pass " }, default)).Outcome);
        Assert.Equal(AddSkiResortResult.Added, (await aliceUser.SavedSkiResorts.AddAsync(Crystal, default)).Outcome);
        Assert.Equal(AddSkiResortResult.Added, (await aliceUser.SavedSkiResorts.AddAsync(Crystal with { Name = "Crystal again" }, default)).Outcome);

        var saved = await aliceUser.SavedSkiResorts.ListAsync(default);
        Assert.Equal(
            [("Stevens Pass", 47.74, -121.09, (double?)1241, Stevens.Link), ("Crystal Mountain", 46.93, -121.47, null, null),
                ("Crystal again", 46.93, -121.47, null, null)],
            saved.Select(resort => (resort.Name, resort.Latitude, resort.Longitude, resort.Elevation, resort.Link)));
        Assert.Empty(await bobUser.SavedSkiResorts.ListAsync(default));
        Assert.False(await bobUser.SavedSkiResorts.RenameAsync(saved[0].Id, "Mine", default));
        Assert.False(await bobUser.SavedSkiResorts.RemoveAsync(saved[0].Id, default));

        Assert.True(await aliceUser.SavedSkiResorts.RenameAsync(saved[0].Id, " Stevens ", default));
        Assert.True(await aliceUser.SavedSkiResorts.RemoveAsync(saved[1].Id, default));
        Assert.False(await aliceUser.SavedSkiResorts.RemoveAsync(saved[1].Id, default));
        Assert.Equal(["Stevens", "Crystal again"], (await aliceUser.SavedSkiResorts.ListAsync(default)).Select(resort => resort.Name));
        Assert.Equal(Stevens.Link, (await aliceUser.SavedSkiResorts.ListAsync(default))[0].Link);

        var hosts = await aliceUser.SkiResorts.ListAsync(default);
        Assert.Equal([(saved[0].Id, "Stevens"), (saved[2].Id, "Crystal again")], hosts.Select(resort => (resort.Id, resort.Name)));
        Assert.Empty(await bobUser.SkiResorts.ListAsync(default));

        Assert.Equal(
            [(alice, saved[0].Id), (alice, saved[1].Id), (alice, saved[2].Id), (alice, saved[0].Id), (alice, saved[1].Id)],
            published.Changes);
    }

    [PostgresFact]
    public async Task EachOwnerCanSaveAtMostTwelveResortsAndInvalidResortsAreRejected()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = await MigrateAsync(database);
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var published = new Published();
        await using var services = UserServices(database, published);
        await using var aliceUser = await OpenAsync(services, alice);
        await using var bobUser = await OpenAsync(services, bob);

        for (var index = 1; index <= ISkiResorts.MaxResorts; index++)
            Assert.Equal(AddSkiResortResult.Added, (await aliceUser.SavedSkiResorts.AddAsync(Crystal with { Name = $"Resort {index}" }, default)).Outcome);

        Assert.Equal(AddSkiResortResult.LimitReached, (await aliceUser.SavedSkiResorts.AddAsync(Stevens, default)).Outcome);
        Assert.Equal(AddSkiResortResult.Added, (await bobUser.SavedSkiResorts.AddAsync(Stevens, default)).Outcome);
        Assert.Equal(ISkiResorts.MaxResorts, (await aliceUser.SavedSkiResorts.ListAsync(default)).Count);
        Assert.Equal(ISkiResorts.MaxResorts + 1, published.Changes.Count);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            aliceUser.SavedSkiResorts.AddAsync(Stevens with { Link = new("http://www.stevenspass.com/") }, default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            bobUser.SavedSkiResorts.AddAsync(Stevens with { Name = new string('n', SkiResortRules.MaxNameLength + 1) }, default));
        var first = (await aliceUser.SavedSkiResorts.ListAsync(default))[0];
        await Assert.ThrowsAsync<ArgumentException>(() => aliceUser.SavedSkiResorts.RenameAsync(first.Id, " ", default));

        Assert.True(await aliceUser.SavedSkiResorts.RemoveAsync(first.Id, default));
        Assert.Equal(AddSkiResortResult.Added, (await aliceUser.SavedSkiResorts.AddAsync(Stevens, default)).Outcome);
        Assert.Equal("Stevens Pass", (await aliceUser.SavedSkiResorts.ListAsync(default))[^1].Name);
        Assert.Single(await bobUser.SavedSkiResorts.ListAsync(default));
    }

    [PostgresFact]
    public async Task ResortsLiveInTheMountainsSchema()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = await MigrateAsync(database);
        await using var db = await factory.CreateDbContextAsync();

        var tables = await db.Database.SqlQuery<string>($"""
            SELECT table_schema || '.' || table_name AS "Value" FROM information_schema.tables
            WHERE table_schema = 'mountains' ORDER BY 1
            """).ToListAsync();
        Assert.Equal(["mountains.__ef_migrations_mountains", "mountains.resorts"], tables);
    }

    private static IServiceCollection MountainsServices()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddMountains();
        return builder.Services;
    }

    private static async Task<IDbContextFactory<TayOsDbContext>> MigrateAsync(PostgresTestDatabase database)
    {
        var services = MountainsServices();
        await using var model = services.BuildServiceProvider();
        var factory = database.CreateContextFactory(model.GetServices<IDbModelBuilderPlugin>());
        await PostgresTestDatabase.ApplyMigrationsAsync(factory, services);
        return factory;
    }

    /// <summary>Platform services that open users against <paramref name="database"/>, recording published changes.</summary>
    private static ServiceProvider UserServices(PostgresTestDatabase database, Published published)
    {
        var builder = Host.CreateApplicationBuilder();
        var services = builder.Services;
        services.AddSingleton<IOwnerChangePublisher>(published);
        services.AddSingleton(TimeProvider.System);
        services.AddTaylorOsExecutionScopes();
        services.AddTaylorOsPostgres(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:taylordb"] = database.ConnectionString }).Build(), isDevelopment: true);
        builder.TayOs.AddMountains();
        services.AddOwnerChanges();
        services.AddTayOsUserHost();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<IOpenTayOsUser> OpenAsync(IServiceProvider services, Guid owner) =>
        await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);

    /// <summary>Records each owner and resort told its resort changed.</summary>
    private sealed class Published : IOwnerChangePublisher
    {
        public List<(Guid Owner, long Resort)> Changes { get; } = [];

        public void Publish(Guid ownerId, ChangeTopic topic)
        {
            Assert.Equal(ISkiResorts.Changed, topic with { Alias = null });
            Changes.Add((ownerId, long.Parse(topic.Alias!, System.Globalization.CultureInfo.InvariantCulture)));
        }
    }
}
