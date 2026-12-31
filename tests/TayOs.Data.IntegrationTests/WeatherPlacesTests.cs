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
    private static readonly WeatherLocation Oregon = new(1, "Portland", "Oregon", "United States", 45.52, -122.68);
    private static readonly WeatherLocation Maine = new(2, "Portland", "Maine", "United States", 43.66, -70.26);

    [PostgresFact]
    public async Task PlacesPersistPrivatelyAndDeletingTheDefaultDoesNotPickAnother()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var (places, bobPlaces) = (owners.Alice.SavedWeatherPlaces, owners.Bob.SavedWeatherPlaces);
        var firstSave = await places.SaveAsync(Oregon, default);
        var firstIsDefault = Assert.Single(await places.ListAsync(default)).IsDefault;
        var laterSaves = new[] { await places.SaveAsync(Maine, default), await places.SaveAsync(Oregon, default) };
        var bobSaw = await bobPlaces.ListAsync(default);
        var bobChanged = new[]
        {
            await bobPlaces.RenameAsync(Oregon.Id, "Not mine", default), await bobPlaces.SetDefaultAsync(Oregon.Id, default),
            await bobPlaces.RemoveAsync(Oregon.Id, default),
        };
        var bobSave = await bobPlaces.SaveAsync(Oregon, default);
        var changed = new[]
        {
            await bobPlaces.SetDefaultAsync(Oregon.Id, default), await places.RenameAsync(Oregon.Id, "  Home  ", default),
            await places.SetDefaultAsync(Oregon.Id, default), await places.SetDefaultAsync(Maine.Id, default),
        };
        var (aliceBefore, bobBefore) = (await ListAsync(places), await ListAsync(bobPlaces));
        var revisions = (await places.ListAsync(default)).Concat(await bobPlaces.ListAsync(default)).Select(place => place.Revision).ToArray();
        var maineRevision = Assert.Single(await places.ListAsync(default), place => place.Location == Maine).Revision;
        var removed = await places.RemoveAsync(Maine.Id, default);
        var (aliceAfterRemoval, bobAfterRemoval) = (await ListAsync(places), await ListAsync(bobPlaces));

        // Act
        var resave = await places.SaveAsync(Maine, default);

        // Assert
        Assert.Equal((SaveWeatherPlaceResult.SavedAsDefault, true), (firstSave, firstIsDefault));
        Assert.Equal([SaveWeatherPlaceResult.Saved, SaveWeatherPlaceResult.AlreadySaved], laterSaves);
        Assert.Empty(bobSaw);
        Assert.Equal([false, false, false], bobChanged);
        Assert.Equal(SaveWeatherPlaceResult.SavedAsDefault, bobSave);
        Assert.All(changed, Assert.True);
        Assert.Equal([new SavedWeatherPlace(Maine, null, true), new SavedWeatherPlace(Oregon, "Home", false)], aliceBefore);
        Assert.Equal(new SavedWeatherPlace(Oregon, null, true), Assert.Single(bobBefore));
        Assert.DoesNotContain(Guid.Empty, revisions);
        Assert.Equal(revisions.Length, revisions.Distinct().Count());
        Assert.True(removed);
        Assert.Equal(new SavedWeatherPlace(Oregon, "Home", false), Assert.Single(aliceAfterRemoval));
        Assert.True(Assert.Single(bobAfterRemoval).IsDefault);
        // Oregon is still saved, so a place is the default only because none is.
        Assert.Equal(SaveWeatherPlaceResult.SavedAsDefault, resave);
        var resaved = Assert.Single(await places.ListAsync(default), place => place.IsDefault);
        Assert.Equal(Maine, resaved.Location);
        // Saving the same location again is a new source for agent approvals.
        Assert.NotEqual(maineRevision, resaved.Revision);
        var (alice, bob) = (owners.AliceId, owners.BobId);
        Assert.Equal([alice, alice, bob, bob, alice, alice, alice, alice, alice], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task UnitPreferenceIsPrivateAndUnsetUntilChosen()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var places = owners.Alice.SavedWeatherPlaces;
        var initially = await places.ReadUnitAsync(default);
        var chosen = new[]
        {
            await places.SetUnitAsync(TemperatureUnit.Fahrenheit, default), await places.SetUnitAsync(TemperatureUnit.Fahrenheit, default),
        };
        var (aliceUnit, bobUnit) = (await places.ReadUnitAsync(default), await owners.Bob.SavedWeatherPlaces.ReadUnitAsync(default));

        // Act
        var changed = await places.SetUnitAsync(TemperatureUnit.Celsius, default);

        // Assert
        Assert.Null(initially);
        Assert.Equal([true, false], chosen);
        Assert.Equal(TemperatureUnit.Fahrenheit, aliceUnit);
        Assert.Null(bobUnit);
        Assert.True(changed);
        Assert.Equal(TemperatureUnit.Celsius, await places.ReadUnitAsync(default));
    }

    [PostgresFact]
    public async Task PlacesLiveInTheWeatherSchema()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        var factory = await MigrateAsync(database);
        await using var db = await factory.CreateDbContextAsync();

        // Act
        var tables = await db.Database.SqlQuery<string>($"""
            SELECT table_schema || '.' || table_name AS "Value" FROM information_schema.tables
            WHERE table_name LIKE '%weather%' OR table_schema = 'weather' ORDER BY 1
            """).ToListAsync();

        // Assert
        Assert.Equal(["weather.__ef_migrations_weather", "weather.places", "weather.preferences"], tables);
    }

    /// <summary>Lists the saved places without their revisions, which each save generates.</summary>
    private static async Task<SavedWeatherPlace[]> ListAsync(IWeatherPlaces places) =>
        [.. (await places.ListAsync(default)).Select(place => place with { Revision = Guid.Empty })];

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
            return new TwoOwners(services, await WeatherPlacesTests.OpenAsync(services, aliceId),
                await WeatherPlacesTests.OpenAsync(services, bobId), aliceId, bobId, published);
        }

        public async ValueTask DisposeAsync()
        {
            await bob.DisposeAsync();
            await alice.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    /// <summary>Records the owners told their saved places changed.</summary>
    private sealed class Published : IOwnerChangePublisher
    {
        public List<Guid> Owners { get; } = [];

        public void Publish(Guid ownerId, ChangeTopic topic) => Owners.Add(ownerId);
    }
}
