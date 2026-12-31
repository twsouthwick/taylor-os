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
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var (resorts, bobResorts) = (owners.Alice.SavedSkiResorts, owners.Bob.SavedSkiResorts);
        var added = new[]
        {
            (await resorts.AddAsync(Stevens with { Name = "  Stevens Pass " }, default)).Outcome,
            (await resorts.AddAsync(Crystal, default)).Outcome,
            (await resorts.AddAsync(Crystal with { Name = "Crystal again" }, default)).Outcome,
        };
        var saved = await resorts.ListAsync(default);
        var bobSaw = await bobResorts.ListAsync(default);
        var bobChanged = new[] { await bobResorts.RenameAsync(saved[0].Id, "Mine", default), await bobResorts.RemoveAsync(saved[0].Id, default) };
        var renamed = await resorts.RenameAsync(saved[0].Id, " Stevens ", default);

        // Act
        var (removed, removedAgain) = (await resorts.RemoveAsync(saved[1].Id, default), await resorts.RemoveAsync(saved[1].Id, default));

        // Assert
        Assert.All(added, outcome => Assert.Equal(AddSkiResortResult.Added, outcome));
        Assert.Equal(
            [("Stevens Pass", 47.74, -121.09, (double?)1241, Stevens.Link), ("Crystal Mountain", 46.93, -121.47, null, null),
                ("Crystal again", 46.93, -121.47, null, null)],
            saved.Select(resort => (resort.Name, resort.Latitude, resort.Longitude, resort.Elevation, resort.Link)));
        Assert.Empty(bobSaw);
        Assert.Equal([false, false], bobChanged);
        Assert.Equal((true, true, false), (renamed, removed, removedAgain));
        var listed = await resorts.ListAsync(default);
        Assert.Equal([("Stevens", Stevens.Link), ("Crystal again", null)], listed.Select(resort => (resort.Name, resort.Link)));
        Assert.Equal([(saved[0].Id, "Stevens"), (saved[2].Id, "Crystal again")],
            (await owners.Alice.SkiResorts.ListAsync(default)).Select(resort => (resort.Id, resort.Name)));
        Assert.Empty(await owners.Bob.SkiResorts.ListAsync(default));
        var alice = owners.AliceId;
        Assert.Equal(
            [(alice, saved[0].Id), (alice, saved[1].Id), (alice, saved[2].Id), (alice, saved[0].Id), (alice, saved[1].Id)],
            owners.Published.Changes);
    }

    [PostgresFact]
    public async Task EachOwnerCanSaveAtMostTwelveResortsAndInvalidResortsAreRejected()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var (resorts, bobResorts) = (owners.Alice.SavedSkiResorts, owners.Bob.SavedSkiResorts);
        var filled = new List<AddSkiResortResult>();
        for (var index = 1; index <= ISkiResorts.MaxResorts; index++)
            filled.Add((await resorts.AddAsync(Crystal with { Name = $"Resort {index}" }, default)).Outcome);
        var overLimit = (await resorts.AddAsync(Stevens, default)).Outcome;
        var bobAdded = (await bobResorts.AddAsync(Stevens, default)).Outcome;
        var countAtLimit = (await resorts.ListAsync(default)).Count;
        var publishedAtLimit = owners.Published.Changes.Count;
        var first = (await resorts.ListAsync(default))[0];
        var invalid = new[]
        {
            await Record.ExceptionAsync(() => resorts.AddAsync(Stevens with { Link = new("http://www.stevenspass.com/") }, default)),
            await Record.ExceptionAsync(() =>
                bobResorts.AddAsync(Stevens with { Name = new string('n', SkiResortRules.MaxNameLength + 1) }, default)),
            await Record.ExceptionAsync(() => resorts.RenameAsync(first.Id, " ", default)),
        };
        var removed = await resorts.RemoveAsync(first.Id, default);

        // Act
        var addedAfterRemoval = (await resorts.AddAsync(Stevens, default)).Outcome;

        // Assert
        Assert.All(filled, outcome => Assert.Equal(AddSkiResortResult.Added, outcome));
        Assert.Equal((AddSkiResortResult.LimitReached, AddSkiResortResult.Added), (overLimit, bobAdded));
        Assert.Equal((ISkiResorts.MaxResorts, ISkiResorts.MaxResorts + 1), (countAtLimit, publishedAtLimit));
        Assert.All(invalid, error => Assert.IsType<ArgumentException>(error));
        Assert.True(removed);
        Assert.Equal(AddSkiResortResult.Added, addedAfterRemoval);
        Assert.Equal("Stevens Pass", (await resorts.ListAsync(default))[^1].Name);
        Assert.Single(await bobResorts.ListAsync(default));
    }

    [PostgresFact]
    public async Task ResortsLiveInTheMountainsSchema()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var factory = await MigrateAsync(database);
        await using var db = await factory.CreateDbContextAsync();

        // Act
        var tables = await db.Database.SqlQuery<string>($"""
            SELECT table_schema || '.' || table_name AS "Value" FROM information_schema.tables
            WHERE table_schema = 'mountains' ORDER BY 1
            """).ToListAsync();

        // Assert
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

    /// <summary>Alice and Bob, opened against a migrated database, with the resort changes published to them.</summary>
    private sealed class TwoOwners(ServiceProvider services, IOpenTayOsUser alice, IOpenTayOsUser bob, Guid aliceId, Published published)
        : IAsyncDisposable
    {
        public IOpenTayOsUser Alice => alice;

        public IOpenTayOsUser Bob => bob;

        public Guid AliceId => aliceId;

        public Published Published => published;

        public static async Task<TwoOwners> OpenAsync(PostgresTestDatabase database)
        {
            var factory = await MigrateAsync(database);
            var users = new AppUserStore(factory, new FakeTimeProvider());
            var aliceId = await users.ResolveAsync("https://login.example.test", "alice", null, default);
            var bobId = await users.ResolveAsync("https://login.example.test", "bob", null, default);
            var published = new Published();
            var services = UserServices(database, published);
            return new TwoOwners(services, await SkiResortsTests.OpenAsync(services, aliceId), await SkiResortsTests.OpenAsync(services, bobId), aliceId, published);
        }

        public async ValueTask DisposeAsync()
        {
            await bob.DisposeAsync();
            await alice.DisposeAsync();
            await services.DisposeAsync();
        }
    }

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
