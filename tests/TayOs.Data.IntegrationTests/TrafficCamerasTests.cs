using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using TayOs.Traffic;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class TrafficCamerasTests(PostgresFixture postgres)
{
    private const string Source = "catalog";

    private static readonly TrafficCameraListing Summit = new("8205", "I-90 at MP 52: Snoqualmie Summit");
    private static readonly TrafficCameraListing Bridge = new("9000", "SR 520 @ MP 0.07: I-5 Interchange");

    [PostgresFact]
    public async Task CamerasPersistPrivatelyInTheOrderTheyWereAdded()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var (cameras, bobCameras) = (owners.Alice.TrafficCameras, owners.Bob.TrafficCameras);
        var added = new[]
        {
            (await cameras.AddAsync(Source, Bridge, default)).Outcome,
            (await cameras.AddAsync(Source, Summit, default)).Outcome,
            (await cameras.AddAsync(Source, Summit with { Name = "Renamed" }, default)).Outcome,
            (await cameras.AddAsync("other", Summit, default)).Outcome,
        };
        var saved = await cameras.ListAsync(default);
        var bobSaw = await bobCameras.ListAsync(default);
        var bobRemoved = await bobCameras.RemoveAsync(saved[0].Id, default);
        var bobAdded = (await bobCameras.AddAsync(Source, Summit, default)).Outcome;

        // Act
        var (removed, removedAgain) = (await cameras.RemoveAsync(saved[0].Id, default), await cameras.RemoveAsync(saved[0].Id, default));

        // Assert
        Assert.Equal(
            [AddTrafficCameraResult.Added, AddTrafficCameraResult.Added, AddTrafficCameraResult.AlreadySaved, AddTrafficCameraResult.Added],
            added);
        Assert.Equal([(Source, "9000", Bridge.Name), (Source, "8205", Summit.Name), ("other", "8205", Summit.Name)],
            saved.Select(camera => (camera.Source, camera.CameraId, camera.Name)));
        Assert.Empty(bobSaw);
        Assert.Equal((false, AddTrafficCameraResult.Added), (bobRemoved, bobAdded));
        Assert.Equal((true, false), (removed, removedAgain));
        Assert.Equal(["8205", "8205"], (await cameras.ListAsync(default)).Select(camera => camera.CameraId));
        Assert.Equal(Summit.Name, Assert.Single(await bobCameras.ListAsync(default)).Name);
        var (alice, bob) = (owners.AliceId, owners.BobId);
        Assert.Equal([alice, alice, alice, bob, alice], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task EachOwnerCanSaveAtMostTwelveCameras()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var cameras = owners.Alice.TrafficCameras;
        var filled = new List<AddTrafficCameraResult>();
        for (var index = 1; index <= ITrafficCameras.MaxCameras; index++)
            filled.Add((await cameras.AddAsync(Source, new($"{index}", $"Camera {index}"), default)).Outcome);
        var atLimit = new[]
        {
            (await cameras.AddAsync(Source, new("13", "Camera 13"), default)).Outcome,
            (await cameras.AddAsync(Source, new("1", "Camera 1"), default)).Outcome,
            (await owners.Bob.TrafficCameras.AddAsync(Source, new("13", "Camera 13"), default)).Outcome,
        };
        var countAtLimit = (await cameras.ListAsync(default)).Count;
        var publishedAtLimit = owners.Published.Owners.Count;
        var removed = await cameras.RemoveAsync((await cameras.ListAsync(default))[0].Id, default);

        // Act
        var addedAfterRemoval = (await cameras.AddAsync(Source, new("13", "Camera 13"), default)).Outcome;

        // Assert
        Assert.All(filled, outcome => Assert.Equal(AddTrafficCameraResult.Added, outcome));
        Assert.Equal([AddTrafficCameraResult.LimitReached, AddTrafficCameraResult.AlreadySaved, AddTrafficCameraResult.Added], atLimit);
        Assert.Equal((ITrafficCameras.MaxCameras, ITrafficCameras.MaxCameras + 1), (countAtLimit, publishedAtLimit));
        Assert.True(removed);
        Assert.Equal(AddTrafficCameraResult.Added, addedAfterRemoval);
        Assert.Equal("13", (await cameras.ListAsync(default))[^1].CameraId);
    }

    [PostgresFact]
    public async Task NearbyResortCamerasAreOffUntilEachOwnerTurnsThemOn()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var preferences = owners.Alice.TrafficPreferences;
        var initially = await preferences.ReadNearbyResortCamerasAsync(default);
        await preferences.SetNearbyResortCamerasAsync(false, default);
        var publishedWhileOff = owners.Published.Preferences.Count;
        await preferences.SetNearbyResortCamerasAsync(true, default);
        await preferences.SetNearbyResortCamerasAsync(true, default);
        var (aliceOn, bobOn) = (await preferences.ReadNearbyResortCamerasAsync(default),
            await owners.Bob.TrafficPreferences.ReadNearbyResortCamerasAsync(default));

        // Act
        await preferences.SetNearbyResortCamerasAsync(false, default);

        // Assert
        Assert.False(initially);
        Assert.Equal(0, publishedWhileOff);
        Assert.Equal((true, false), (aliceOn, bobOn));
        Assert.False(await preferences.ReadNearbyResortCamerasAsync(default));
        Assert.Equal([owners.AliceId, owners.AliceId], owners.Published.Preferences);
    }

    [PostgresFact]
    public async Task CamerasLiveInTheTrafficSchema()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var factory = await MigrateAsync(database);
        await using var db = await factory.CreateDbContextAsync();

        // Act
        var tables = await db.Database.SqlQuery<string>($"""
            SELECT table_schema || '.' || table_name AS "Value" FROM information_schema.tables
            WHERE table_schema = 'traffic' ORDER BY 1
            """).ToListAsync();

        // Assert
        Assert.Equal(["traffic.__ef_migrations_traffic", "traffic.cameras", "traffic.preferences"], tables);
    }

    private static IServiceCollection TrafficServices()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddTraffic();
        return builder.Services;
    }

    private static async Task<IDbContextFactory<TayOsDbContext>> MigrateAsync(PostgresTestDatabase database)
    {
        var services = TrafficServices();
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
        builder.TayOs.AddTraffic();
        services.AddOwnerChanges();
        services.AddTayOsUserHost();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<IOpenTayOsUser> OpenAsync(IServiceProvider services, Guid owner) =>
        await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);

    /// <summary>Alice and Bob, opened against a migrated database, with the changes published to them.</summary>
    private sealed class TwoOwners(ServiceProvider services, IOpenTayOsUser alice, IOpenTayOsUser bob, Guid aliceId, Guid bobId, Published published)
        : IAsyncDisposable
    {
        public IOpenTayOsUser Alice => alice;

        public IOpenTayOsUser Bob => bob;

        public Guid AliceId => aliceId;

        public Guid BobId => bobId;

        public Published Published => published;

        public static async Task<TwoOwners> OpenAsync(PostgresTestDatabase database)
        {
            var factory = await MigrateAsync(database);
            var users = new AppUserStore(factory, new FakeTimeProvider());
            var aliceId = await users.ResolveAsync("https://login.example.test", "alice", null, default);
            var bobId = await users.ResolveAsync("https://login.example.test", "bob", null, default);
            var published = new Published();
            var services = UserServices(database, published);
            return new TwoOwners(services, await TrafficCamerasTests.OpenAsync(services, aliceId), await TrafficCamerasTests.OpenAsync(services, bobId), aliceId, bobId, published);
        }

        public async ValueTask DisposeAsync()
        {
            await bob.DisposeAsync();
            await alice.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    /// <summary>Records the owners told their saved cameras or Traffic choices changed.</summary>
    private sealed class Published : IOwnerChangePublisher
    {
        public List<Guid> Owners { get; } = [];
        public List<Guid> Preferences { get; } = [];

        public void Publish(Guid ownerId, ChangeTopic topic)
        {
            if (topic == ITrafficPreferences.Changed)
            {
                Preferences.Add(ownerId);
                return;
            }
            Assert.Equal(ITrafficCameras.Changed, topic);
            Owners.Add(ownerId);
        }
    }
}
