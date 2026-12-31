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
    public async Task ResortsAreSavedPrivatelyInTheOrderTheyWereAdded()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var aliceResorts = owners.Alice.SavedSkiResorts;

        // Act
        var outcomes = new[]
        {
            (await aliceResorts.AddAsync(Stevens with { Name = "  Stevens Pass " }, default)).Outcome,
            (await aliceResorts.AddAsync(Crystal, default)).Outcome,
            (await aliceResorts.AddAsync(Crystal with { Name = "Crystal again" }, default)).Outcome,
        };

        // Assert
        Assert.All(outcomes, outcome => Assert.Equal(AddSkiResortResult.Added, outcome));
        var saved = await aliceResorts.ListAsync(default);
        Assert.Equal(
            [("Stevens Pass", 47.74, -121.09, (double?)1241, Stevens.Link), ("Crystal Mountain", 46.93, -121.47, null, null),
                ("Crystal again", 46.93, -121.47, null, null)],
            saved.Select(resort => (resort.Name, resort.Latitude, resort.Longitude, resort.Elevation, resort.Link)));
        Assert.Equal(saved.Select(resort => resort.Id), (await owners.Alice.SkiResorts.ListAsync(default)).Select(resort => resort.Id));
        Assert.Empty(await owners.Bob.SavedSkiResorts.ListAsync(default));
        Assert.Empty(await owners.Bob.SkiResorts.ListAsync(default));
        Assert.Equal(saved.Select(resort => (owners.AliceId, resort.Id)), owners.Published.Changes);
    }

    [PostgresFact]
    public async Task AnotherOwnerCannotRenameOrRemoveAResort()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        await owners.Alice.SavedSkiResorts.AddAsync(Stevens, default);
        var resortId = Assert.Single(await owners.Alice.SavedSkiResorts.ListAsync(default)).Id;
        var bobResorts = owners.Bob.SavedSkiResorts;

        // Act
        var changed = new[] { await bobResorts.RenameAsync(resortId, "Mine", default), await bobResorts.RemoveAsync(resortId, default) };

        // Assert
        Assert.Equal([false, false], changed);
        Assert.Equal("Stevens Pass", Assert.Single(await owners.Alice.SavedSkiResorts.ListAsync(default)).Name);
        Assert.Equal([(owners.AliceId, resortId)], owners.Published.Changes);
    }

    [PostgresFact]
    public async Task ARenamedResortKeepsItsPlaceAndLink()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var resorts = owners.Alice.SavedSkiResorts;
        await resorts.AddAsync(Stevens, default);
        await resorts.AddAsync(Crystal, default);
        var saved = await resorts.ListAsync(default);

        // Act
        var renamed = await resorts.RenameAsync(saved[0].Id, " Stevens ", default);

        // Assert
        Assert.True(renamed);
        var listed = await resorts.ListAsync(default);
        Assert.Equal([("Stevens", Stevens.Link), ("Crystal Mountain", null)], listed.Select(resort => (resort.Name, resort.Link)));
        Assert.Equal([(saved[0].Id, "Stevens"), (saved[1].Id, "Crystal Mountain")],
            (await owners.Alice.SkiResorts.ListAsync(default)).Select(resort => (resort.Id, resort.Name)));
        Assert.Equal((owners.AliceId, saved[0].Id), owners.Published.Changes[^1]);
    }

    [PostgresFact]
    public async Task ARemovedResortLeavesTheSavedListAndItsHostOnce()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var resorts = owners.Alice.SavedSkiResorts;
        await resorts.AddAsync(Stevens, default);
        await resorts.AddAsync(Crystal, default);
        await resorts.AddAsync(Crystal with { Name = "Crystal again" }, default);
        var saved = await resorts.ListAsync(default);

        // Act
        var removed = await resorts.RemoveAsync(saved[1].Id, default);

        // Assert
        Assert.True(removed);
        Assert.False(await resorts.RemoveAsync(saved[1].Id, default));
        Assert.Equal(["Stevens Pass", "Crystal again"], (await resorts.ListAsync(default)).Select(resort => resort.Name));
        Assert.Equal([saved[0].Id, saved[2].Id], (await owners.Alice.SkiResorts.ListAsync(default)).Select(resort => resort.Id));
        Assert.Equal((owners.AliceId, saved[1].Id), owners.Published.Changes[^1]);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTwelveResortLimitAppliesToEachOwner(bool anotherOwner)
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        for (var index = 1; index <= ISkiResorts.MaxResorts; index++)
            await owners.Alice.SavedSkiResorts.AddAsync(Crystal with { Name = $"Resort {index}" }, default);
        var resorts = (anotherOwner ? owners.Bob : owners.Alice).SavedSkiResorts;

        // Act
        var added = await resorts.AddAsync(Stevens, default);

        // Assert
        Assert.Equal(anotherOwner ? AddSkiResortResult.Added : AddSkiResortResult.LimitReached, added.Outcome);
        Assert.Equal(ISkiResorts.MaxResorts, (await owners.Alice.SavedSkiResorts.ListAsync(default)).Count);
        Assert.Equal(ISkiResorts.MaxResorts + (anotherOwner ? 1 : 0), owners.Published.Changes.Count);
    }

    [PostgresFact]
    public async Task RemovingAResortAtTheLimitMakesRoomForAnother()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var resorts = owners.Alice.SavedSkiResorts;
        for (var index = 1; index <= ISkiResorts.MaxResorts; index++)
            await resorts.AddAsync(Crystal with { Name = $"Resort {index}" }, default);
        await resorts.RemoveAsync((await resorts.ListAsync(default))[0].Id, default);

        // Act
        var added = await resorts.AddAsync(Stevens, default);

        // Assert
        Assert.Equal(AddSkiResortResult.Added, added.Outcome);
        var listed = await resorts.ListAsync(default);
        Assert.Equal(ISkiResorts.MaxResorts, listed.Count);
        Assert.Equal("Stevens Pass", listed[^1].Name);
    }

    [PostgresTheory]
    [InlineData("insecure link")]
    [InlineData("long name")]
    [InlineData("blank rename")]
    public async Task InvalidResortsAndNamesAreRejected(string invalid)
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var resorts = owners.Alice.SavedSkiResorts;
        await resorts.AddAsync(Crystal, default);
        var savedId = Assert.Single(await resorts.ListAsync(default)).Id;
        Func<Task> save = invalid switch
        {
            "insecure link" => () => resorts.AddAsync(Stevens with { Link = new("http://www.stevenspass.com/") }, default),
            "long name" => () => resorts.AddAsync(Stevens with { Name = new string('n', SkiResortRules.MaxNameLength + 1) }, default),
            _ => () => resorts.RenameAsync(savedId, " ", default),
        };

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(save);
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
