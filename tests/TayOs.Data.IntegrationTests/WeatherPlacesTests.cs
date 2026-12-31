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
    public async Task TheFirstSavedPlaceIsTheDefaultAndEachPlaceIsSavedOncePerOwner()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var places = owners.Alice.SavedWeatherPlaces;

        // Act
        var outcomes = new[]
        {
            await places.SaveAsync(Oregon, default), await places.SaveAsync(Maine, default), await places.SaveAsync(Oregon, default),
        };

        // Assert
        Assert.Equal([SaveWeatherPlaceResult.SavedAsDefault, SaveWeatherPlaceResult.Saved, SaveWeatherPlaceResult.AlreadySaved], outcomes);
        Assert.Equal([new SavedWeatherPlace(Oregon, null, true), new SavedWeatherPlace(Maine, null, false)], await ListAsync(places));
        Assert.Empty(await owners.Bob.SavedWeatherPlaces.ListAsync(default));
        Assert.Equal([owners.AliceId, owners.AliceId], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task AnotherOwnerCannotChangeAPlaceItHasNotSaved()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        await owners.Alice.SavedWeatherPlaces.SaveAsync(Oregon, default);
        var bobPlaces = owners.Bob.SavedWeatherPlaces;

        // Act
        var changed = new[]
        {
            await bobPlaces.RenameAsync(Oregon.Id, "Not mine", default), await bobPlaces.SetDefaultAsync(Oregon.Id, default),
            await bobPlaces.RemoveAsync(Oregon.Id, default),
        };

        // Assert
        Assert.Equal([false, false, false], changed);
        Assert.Equal(new SavedWeatherPlace(Oregon, null, true), Assert.Single(await ListAsync(owners.Alice.SavedWeatherPlaces)));
        Assert.Equal([owners.AliceId], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task AnotherOwnerSavesTheSameLocationAsItsOwnDefaultAndSource()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        await owners.Alice.SavedWeatherPlaces.SaveAsync(Oregon, default);

        // Act
        var saved = await owners.Bob.SavedWeatherPlaces.SaveAsync(Oregon, default);

        // Assert
        Assert.Equal(SaveWeatherPlaceResult.SavedAsDefault, saved);
        var bobPlace = Assert.Single(await owners.Bob.SavedWeatherPlaces.ListAsync(default));
        var alicePlace = Assert.Single(await owners.Alice.SavedWeatherPlaces.ListAsync(default));
        Assert.Equal((Oregon, true), (bobPlace.Location, bobPlace.IsDefault));
        Assert.NotEqual(Guid.Empty, bobPlace.Revision);
        Assert.NotEqual(alicePlace.Revision, bobPlace.Revision);
        Assert.Equal([owners.AliceId, owners.BobId], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task RenamingAPlaceSavesTheTrimmedName()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var places = owners.Alice.SavedWeatherPlaces;
        await places.SaveAsync(Oregon, default);

        // Act
        var renamed = await places.RenameAsync(Oregon.Id, "  Home  ", default);

        // Assert
        Assert.True(renamed);
        Assert.Equal(new SavedWeatherPlace(Oregon, "Home", true), Assert.Single(await ListAsync(places)));
        Assert.Equal([owners.AliceId, owners.AliceId], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task SettingADefaultMovesItFromTheOtherPlace()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var places = owners.Alice.SavedWeatherPlaces;
        await places.SaveAsync(Oregon, default);
        await places.SaveAsync(Maine, default);

        // Act
        var set = await places.SetDefaultAsync(Maine.Id, default);

        // Assert
        Assert.True(set);
        Assert.Equal([new SavedWeatherPlace(Maine, null, true), new SavedWeatherPlace(Oregon, null, false)], await ListAsync(places));
        var revisions = (await places.ListAsync(default)).Select(place => place.Revision).ToArray();
        Assert.DoesNotContain(Guid.Empty, revisions);
        Assert.Equal(revisions.Length, revisions.Distinct().Count());
        Assert.Equal([owners.AliceId, owners.AliceId, owners.AliceId], owners.Published.Owners);
    }

    [PostgresFact]
    public async Task RemovingTheDefaultPlaceDoesNotPickAnother()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var places = owners.Alice.SavedWeatherPlaces;
        await places.SaveAsync(Oregon, default);
        await places.SaveAsync(Maine, default);
        await places.SetDefaultAsync(Maine.Id, default);
        await owners.Bob.SavedWeatherPlaces.SaveAsync(Maine, default);

        // Act
        var removed = await places.RemoveAsync(Maine.Id, default);

        // Assert
        Assert.True(removed);
        Assert.Equal(new SavedWeatherPlace(Oregon, null, false), Assert.Single(await ListAsync(places)));
        Assert.True(Assert.Single(await owners.Bob.SavedWeatherPlaces.ListAsync(default)).IsDefault);
        Assert.Equal(owners.AliceId, owners.Published.Owners[^1]);
    }

    [PostgresFact]
    public async Task SavingARemovedPlaceAgainMakesItTheDefaultWithANewRevision()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var places = owners.Alice.SavedWeatherPlaces;
        await places.SaveAsync(Maine, default);
        var removedRevision = Assert.Single(await places.ListAsync(default)).Revision;
        await places.RemoveAsync(Maine.Id, default);

        // Act
        var saved = await places.SaveAsync(Maine, default);

        // Assert
        Assert.Equal(SaveWeatherPlaceResult.SavedAsDefault, saved);
        var resaved = Assert.Single(await places.ListAsync(default));
        Assert.Equal((Maine, true), (resaved.Location, resaved.IsDefault));
        // Saving the same location again is a new source for agent approvals.
        Assert.NotEqual(removedRevision, resaved.Revision);
    }

    [PostgresFact]
    public async Task ChoosingAUnitSavesItOnlyForThatOwner()
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);

        // Act
        var changed = await owners.Alice.SavedWeatherPlaces.SetUnitAsync(TemperatureUnit.Fahrenheit, default);

        // Assert
        Assert.True(changed);
        Assert.Equal(TemperatureUnit.Fahrenheit, await owners.Alice.SavedWeatherPlaces.ReadUnitAsync(default));
        Assert.Null(await owners.Bob.SavedWeatherPlaces.ReadUnitAsync(default));
    }

    [PostgresTheory]
    [InlineData(TemperatureUnit.Fahrenheit, false)]
    [InlineData(TemperatureUnit.Celsius, true)]
    public async Task ChoosingAUnitAgainReportsWhetherItChanged(TemperatureUnit unit, bool expected)
    {
        // Arrange
        await using var database = await postgres.CreateEmptyAsync();
        await using var owners = await TwoOwners.OpenAsync(database);
        var places = owners.Alice.SavedWeatherPlaces;
        await places.SetUnitAsync(TemperatureUnit.Fahrenheit, default);

        // Act
        var changed = await places.SetUnitAsync(unit, default);

        // Assert
        Assert.Equal(expected, changed);
        Assert.Equal(unit, await places.ReadUnitAsync(default));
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
