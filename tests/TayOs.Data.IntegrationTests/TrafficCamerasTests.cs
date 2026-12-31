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
    public async Task CamerasAreSavedPrivatelyInOrderOncePerSourceAndCamera()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var cameras = owners.Alice.TrafficCameras;

        // Act
        var outcomes = new[]
        {
            (await cameras.AddAsync(Source, Bridge, default)).Outcome,
            (await cameras.AddAsync(Source, Summit, default)).Outcome,
            (await cameras.AddAsync(Source, Summit with { Name = "Renamed" }, default)).Outcome,
            (await cameras.AddAsync("other", Summit, default)).Outcome,
        };

        // Assert
        Assert.Equal(
            [AddTrafficCameraResult.Added, AddTrafficCameraResult.Added, AddTrafficCameraResult.AlreadySaved, AddTrafficCameraResult.Added],
            outcomes);
        Assert.Equal([(Source, "9000", Bridge.Name), (Source, "8205", Summit.Name), ("other", "8205", Summit.Name)],
            (await cameras.ListAsync(default)).Select(camera => (camera.Source, camera.CameraId, camera.Name)));
        Assert.Empty(await owners.Bob.TrafficCameras.ListAsync(default));
        Assert.Equal([owners.AliceId, owners.AliceId, owners.AliceId], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task AnotherOwnerCannotRemoveACamera()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        await owners.Alice.TrafficCameras.AddAsync(Source, Summit, default);
        var saved = Assert.Single(await owners.Alice.TrafficCameras.ListAsync(default));

        // Act
        var removed = await owners.Bob.TrafficCameras.RemoveAsync(saved.Id, default);

        // Assert
        Assert.False(removed);
        Assert.Equal(saved.Id, Assert.Single(await owners.Alice.TrafficCameras.ListAsync(default)).Id);
        Assert.Equal([owners.AliceId], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task AnotherOwnerCanSaveTheSameCamera()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        await owners.Alice.TrafficCameras.AddAsync(Source, Summit, default);

        // Act
        var added = await owners.Bob.TrafficCameras.AddAsync(Source, Summit, default);

        // Assert
        Assert.Equal(AddTrafficCameraResult.Added, added.Outcome);
        Assert.Equal(Summit.Name, Assert.Single(await owners.Bob.TrafficCameras.ListAsync(default)).Name);
        Assert.Single(await owners.Alice.TrafficCameras.ListAsync(default));
        Assert.Equal([owners.AliceId, owners.BobId], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task ARemovedCameraLeavesTheListOnce()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var cameras = owners.Alice.TrafficCameras;
        await cameras.AddAsync(Source, Bridge, default);
        await cameras.AddAsync(Source, Summit, default);
        var bridge = (await cameras.ListAsync(default))[0];

        // Act
        var removed = await cameras.RemoveAsync(bridge.Id, default);

        // Assert
        Assert.True(removed);
        Assert.False(await cameras.RemoveAsync(bridge.Id, default));
        Assert.Equal(["8205"], (await cameras.ListAsync(default)).Select(camera => camera.CameraId));
        Assert.Equal([owners.AliceId, owners.AliceId, owners.AliceId], owners.Published.Owners);
    }

    [PostgresTheory]
    [InlineData(false, "13", AddTrafficCameraResult.LimitReached)]
    [InlineData(false, "1", AddTrafficCameraResult.AlreadySaved)]
    [InlineData(true, "13", AddTrafficCameraResult.Added)]
    public async Task TheTwelveCameraLimitAppliesToEachOwner(bool anotherOwner, string cameraId, AddTrafficCameraResult expected)
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        for (var index = 1; index <= ITrafficCameras.MaxCameras; index++)
            await owners.Alice.TrafficCameras.AddAsync(Source, new($"{index}", $"Camera {index}"), default);
        var cameras = (anotherOwner ? owners.Bob : owners.Alice).TrafficCameras;

        // Act
        var added = await cameras.AddAsync(Source, new(cameraId, $"Camera {cameraId}"), default);

        // Assert
        Assert.Equal(expected, added.Outcome);
        Assert.Equal(ITrafficCameras.MaxCameras, (await owners.Alice.TrafficCameras.ListAsync(default)).Count);
        Assert.Equal(ITrafficCameras.MaxCameras + (anotherOwner ? 1 : 0), owners.Published.Owners.Count);
    }

    [PostgresFact]
    public async Task RemovingACameraAtTheLimitMakesRoomForAnother()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var cameras = owners.Alice.TrafficCameras;
        for (var index = 1; index <= ITrafficCameras.MaxCameras; index++)
            await cameras.AddAsync(Source, new($"{index}", $"Camera {index}"), default);
        await cameras.RemoveAsync((await cameras.ListAsync(default))[0].Id, default);

        // Act
        var added = await cameras.AddAsync(Source, new("13", "Camera 13"), default);

        // Assert
        Assert.Equal(AddTrafficCameraResult.Added, added.Outcome);
        var listed = await cameras.ListAsync(default);
        Assert.Equal(ITrafficCameras.MaxCameras, listed.Count);
        Assert.Equal("13", listed[^1].CameraId);
    }

    [PostgresFact]
    public async Task NearbyResortCamerasStayOffWithoutPublishingUntilTurnedOn()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);

        // Act
        await owners.Alice.TrafficPreferences.SetNearbyResortCamerasAsync(false, default);

        // Assert
        Assert.False(await owners.Alice.TrafficPreferences.ReadNearbyResortCamerasAsync(default));
        Assert.Empty(owners.Published.Preferences);
    }

    [PostgresFact]
    public async Task TurningNearbyResortCamerasOnAgainPublishesOnceAndOnlyForThatOwner()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        await owners.Alice.TrafficPreferences.SetNearbyResortCamerasAsync(true, default);

        // Act
        await owners.Alice.TrafficPreferences.SetNearbyResortCamerasAsync(true, default);

        // Assert
        Assert.True(await owners.Alice.TrafficPreferences.ReadNearbyResortCamerasAsync(default));
        Assert.False(await owners.Bob.TrafficPreferences.ReadNearbyResortCamerasAsync(default));
        Assert.Equal([owners.AliceId], owners.Published.Preferences);
    }

    [PostgresFact]
    public async Task TurningNearbyResortCamerasOffAgainIsSavedAndPublished()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        await owners.Alice.TrafficPreferences.SetNearbyResortCamerasAsync(true, default);

        // Act
        await owners.Alice.TrafficPreferences.SetNearbyResortCamerasAsync(false, default);

        // Assert
        Assert.False(await owners.Alice.TrafficPreferences.ReadNearbyResortCamerasAsync(default));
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
