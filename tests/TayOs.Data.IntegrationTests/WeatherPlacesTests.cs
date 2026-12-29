using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using TayOs.Weather;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class WeatherPlacesTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task PlacesPersistPrivatelyAndDeletingTheDefaultDoesNotPickAnother()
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
        IWeatherPlaces Store(Guid owner) => (owner == alice ? aliceUser : bobUser).SavedWeatherPlaces;
        async Task<SavedWeatherPlace[]> ListAsync(Guid owner) =>
            [.. (await Store(owner).ListAsync(default)).Select(place => place with { Revision = Guid.Empty })];

        var oregon = new WeatherLocation(1, "Portland", "Oregon", "United States", 45.52, -122.68);
        var maine = new WeatherLocation(2, "Portland", "Maine", "United States", 43.66, -70.26);
        Assert.Equal(SaveWeatherPlaceResult.SavedAsDefault, await Store(alice).SaveAsync(oregon, default));
        Assert.True(Assert.Single(await Store(alice).ListAsync(default)).IsDefault);
        Assert.Equal(SaveWeatherPlaceResult.Saved, await Store(alice).SaveAsync(maine, default));
        Assert.Equal(SaveWeatherPlaceResult.AlreadySaved, await Store(alice).SaveAsync(oregon, default));
        Assert.Empty(await Store(bob).ListAsync(default));
        Assert.False(await Store(bob).RenameAsync(oregon.Id, "Not mine", default));
        Assert.False(await Store(bob).SetDefaultAsync(oregon.Id, default));
        Assert.False(await Store(bob).RemoveAsync(oregon.Id, default));

        Assert.Equal(SaveWeatherPlaceResult.SavedAsDefault, await Store(bob).SaveAsync(oregon, default));
        Assert.True(await Store(bob).SetDefaultAsync(oregon.Id, default));
        Assert.True(await Store(alice).RenameAsync(oregon.Id, "  Home  ", default));
        Assert.True(await Store(alice).SetDefaultAsync(oregon.Id, default));
        Assert.True(await Store(alice).SetDefaultAsync(maine.Id, default));
        Assert.Equal(
            [new SavedWeatherPlace(maine, null, true), new SavedWeatherPlace(oregon, "Home", false)],
            await ListAsync(alice));
        Assert.Equal(new SavedWeatherPlace(oregon, null, true), Assert.Single(await ListAsync(bob)));
        var revisions = (await Store(alice).ListAsync(default)).Select(place => place.Revision)
            .Concat((await Store(bob).ListAsync(default)).Select(place => place.Revision)).ToArray();
        Assert.DoesNotContain(Guid.Empty, revisions);
        Assert.Equal(revisions.Length, revisions.Distinct().Count());
        var maineRevision = Assert.Single(await Store(alice).ListAsync(default), place => place.Location == maine).Revision;

        Assert.True(await Store(alice).RemoveAsync(maine.Id, default));
        Assert.Equal(new SavedWeatherPlace(oregon, "Home", false), Assert.Single(await ListAsync(alice)));
        Assert.True(Assert.Single(await Store(bob).ListAsync(default)).IsDefault);
        Assert.Equal(SaveWeatherPlaceResult.SavedAsDefault, await Store(alice).SaveAsync(maine, default));
        var resaved = Assert.Single(await Store(alice).ListAsync(default), place => place.IsDefault);
        Assert.Equal(maine, resaved.Location);
        // Saving the same location again is a new source for agent approvals.
        Assert.NotEqual(maineRevision, resaved.Revision);
        Assert.Equal([alice, alice, bob, bob, alice, alice, alice, alice, alice], published.Owners);
    }

    [PostgresFact]
    public async Task UnitPreferenceIsPrivateAndUnsetUntilChosen()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = await MigrateAsync(database);
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        await using var services = UserServices(database, new Published());
        await using var aliceUser = await OpenAsync(services, alice);
        await using var bobUser = await OpenAsync(services, bob);
        IWeatherPlaces Store(Guid owner) => (owner == alice ? aliceUser : bobUser).SavedWeatherPlaces;

        Assert.Null(await Store(alice).ReadUnitAsync(default));
        Assert.True(await Store(alice).SetUnitAsync(TemperatureUnit.Fahrenheit, default));
        Assert.False(await Store(alice).SetUnitAsync(TemperatureUnit.Fahrenheit, default));
        Assert.Equal(TemperatureUnit.Fahrenheit, await Store(alice).ReadUnitAsync(default));
        Assert.Null(await Store(bob).ReadUnitAsync(default));

        Assert.True(await Store(alice).SetUnitAsync(TemperatureUnit.Celsius, default));
        Assert.Equal(TemperatureUnit.Celsius, await Store(alice).ReadUnitAsync(default));
    }

    [PostgresFact]
    public async Task PlacesLiveInTheWeatherSchema()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = await MigrateAsync(database);
        await using var db = await factory.CreateDbContextAsync();

        var tables = await db.Database.SqlQuery<string>($"""
            SELECT table_schema || '.' || table_name AS "Value" FROM information_schema.tables
            WHERE table_name LIKE '%weather%' OR table_schema = 'weather' ORDER BY 1
            """).ToListAsync();
        Assert.Equal(["weather.__ef_migrations_weather", "weather.places", "weather.preferences"], tables);
    }

    private static IServiceCollection WeatherServices()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddWeather();
        return builder.Services;
    }

    private static async Task<IDbContextFactory<TayOsDbContext>> MigrateAsync(PostgresTestDatabase database)
    {
        var services = WeatherServices();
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
        builder.TayOs.AddWeather();
        services.AddOwnerChanges();
        services.AddTayOsUserHost();
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<IOpenTayOsUser> OpenAsync(IServiceProvider services, Guid owner) =>
        await services.GetRequiredService<IOwnerScopeFactory>().OpenUserAsync(owner, default);

    /// <summary>Records the owners told their saved places changed.</summary>
    private sealed class Published : IOwnerChangePublisher
    {
        public List<Guid> Owners { get; } = [];

        public void Publish(Guid ownerId, ChangeTopic topic) => Owners.Add(ownerId);
    }
}
