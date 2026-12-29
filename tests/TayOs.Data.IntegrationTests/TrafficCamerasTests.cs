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

    [PostgresFact]
    public async Task CamerasPersistPrivatelyInTheOrderTheyWereAdded()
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

        var summit = new TrafficCameraListing("8205", "I-90 at MP 52: Snoqualmie Summit");
        var bridge = new TrafficCameraListing("9000", "SR 520 @ MP 0.07: I-5 Interchange");
        Assert.Equal(AddTrafficCameraResult.Added, (await aliceUser.TrafficCameras.AddAsync(Source, bridge, default)).Outcome);
        Assert.Equal(AddTrafficCameraResult.Added, (await aliceUser.TrafficCameras.AddAsync(Source, summit, default)).Outcome);
        Assert.Equal(AddTrafficCameraResult.AlreadySaved,
            (await aliceUser.TrafficCameras.AddAsync(Source, summit with { Name = "Renamed" }, default)).Outcome);
        Assert.Equal(AddTrafficCameraResult.Added, (await aliceUser.TrafficCameras.AddAsync("other", summit, default)).Outcome);

        var saved = await aliceUser.TrafficCameras.ListAsync(default);
        Assert.Equal([(Source, "9000", bridge.Name), (Source, "8205", summit.Name), ("other", "8205", summit.Name)],
            saved.Select(camera => (camera.Source, camera.CameraId, camera.Name)));
        Assert.Empty(await bobUser.TrafficCameras.ListAsync(default));
        Assert.False(await bobUser.TrafficCameras.RemoveAsync(saved[0].Id, default));

        Assert.Equal(AddTrafficCameraResult.Added, (await bobUser.TrafficCameras.AddAsync(Source, summit, default)).Outcome);
        Assert.True(await aliceUser.TrafficCameras.RemoveAsync(saved[0].Id, default));
        Assert.False(await aliceUser.TrafficCameras.RemoveAsync(saved[0].Id, default));
        Assert.Equal(["8205", "8205"], (await aliceUser.TrafficCameras.ListAsync(default)).Select(camera => camera.CameraId));
        Assert.Equal(summit.Name, Assert.Single(await bobUser.TrafficCameras.ListAsync(default)).Name);
        Assert.Equal([alice, alice, alice, bob, alice], published.Owners);
    }

    [PostgresFact]
    public async Task EachOwnerCanSaveAtMostTwelveCameras()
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

        for (var index = 1; index <= ITrafficCameras.MaxCameras; index++)
            Assert.Equal(AddTrafficCameraResult.Added,
                (await aliceUser.TrafficCameras.AddAsync(Source, new($"{index}", $"Camera {index}"), default)).Outcome);

        Assert.Equal(AddTrafficCameraResult.LimitReached, (await aliceUser.TrafficCameras.AddAsync(Source, new("13", "Camera 13"), default)).Outcome);
        Assert.Equal(AddTrafficCameraResult.AlreadySaved, (await aliceUser.TrafficCameras.AddAsync(Source, new("1", "Camera 1"), default)).Outcome);
        Assert.Equal(AddTrafficCameraResult.Added, (await bobUser.TrafficCameras.AddAsync(Source, new("13", "Camera 13"), default)).Outcome);
        Assert.Equal(ITrafficCameras.MaxCameras, (await aliceUser.TrafficCameras.ListAsync(default)).Count);
        Assert.Equal(ITrafficCameras.MaxCameras + 1, published.Owners.Count);

        var first = (await aliceUser.TrafficCameras.ListAsync(default))[0];
        Assert.True(await aliceUser.TrafficCameras.RemoveAsync(first.Id, default));
        Assert.Equal(AddTrafficCameraResult.Added, (await aliceUser.TrafficCameras.AddAsync(Source, new("13", "Camera 13"), default)).Outcome);
        Assert.Equal("13", (await aliceUser.TrafficCameras.ListAsync(default))[^1].CameraId);
    }

    [PostgresFact]
    public async Task NearbyResortCamerasAreOffUntilEachOwnerTurnsThemOn()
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

        Assert.False(await aliceUser.TrafficPreferences.ReadNearbyResortCamerasAsync(default));
        await aliceUser.TrafficPreferences.SetNearbyResortCamerasAsync(false, default);
        Assert.Empty(published.Preferences);

        await aliceUser.TrafficPreferences.SetNearbyResortCamerasAsync(true, default);
        await aliceUser.TrafficPreferences.SetNearbyResortCamerasAsync(true, default);
        Assert.True(await aliceUser.TrafficPreferences.ReadNearbyResortCamerasAsync(default));
        Assert.False(await bobUser.TrafficPreferences.ReadNearbyResortCamerasAsync(default));

        await aliceUser.TrafficPreferences.SetNearbyResortCamerasAsync(false, default);
        Assert.False(await aliceUser.TrafficPreferences.ReadNearbyResortCamerasAsync(default));
        Assert.Equal([alice, alice], published.Preferences);
    }

    [PostgresFact]
    public async Task CamerasLiveInTheTrafficSchema()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = await MigrateAsync(database);
        await using var db = await factory.CreateDbContextAsync();

        var tables = await db.Database.SqlQuery<string>($"""
            SELECT table_schema || '.' || table_name AS "Value" FROM information_schema.tables
            WHERE table_schema = 'traffic' ORDER BY 1
            """).ToListAsync();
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
