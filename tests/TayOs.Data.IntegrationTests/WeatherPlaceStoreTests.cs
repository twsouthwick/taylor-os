using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Weather;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Data.IntegrationTests;

[Collection(AppHostCollection.Name)]
public sealed class WeatherPlaceStoreTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task PlacesPersistPrivatelyAndDeletingTheDefaultDoesNotPickAnother()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        WeatherPlaceStore Store(Guid owner) => new(new OwnerContexts(factory).For(owner));

        var oregon = new WeatherLocation(1, "Portland", "Oregon", "United States", 45.52, -122.68);
        var maine = new WeatherLocation(2, "Portland", "Maine", "United States", 43.66, -70.26);
        Assert.Equal(SaveWeatherPlaceResult.Saved, await Store(alice).SaveAsync(oregon, default));
        Assert.Equal(SaveWeatherPlaceResult.Saved, await Store(alice).SaveAsync(maine, default));
        Assert.Equal(SaveWeatherPlaceResult.AlreadySaved, await Store(alice).SaveAsync(oregon, default));
        Assert.Empty(await Store(bob).ListAsync(default));
        Assert.False(await Store(bob).RenameAsync(oregon.Id, "Not mine", default));
        Assert.False(await Store(bob).SetDefaultAsync(oregon.Id, default));
        Assert.False(await Store(bob).RemoveAsync(oregon.Id, default));

        Assert.Equal(SaveWeatherPlaceResult.Saved, await Store(bob).SaveAsync(oregon, default));
        Assert.True(await Store(bob).SetDefaultAsync(oregon.Id, default));
        Assert.True(await Store(alice).RenameAsync(oregon.Id, "  Home  ", default));
        Assert.True(await Store(alice).SetDefaultAsync(oregon.Id, default));
        Assert.True(await Store(alice).SetDefaultAsync(maine.Id, default));
        Assert.Equal(
            [new SavedWeatherPlace(maine, null, true), new SavedWeatherPlace(oregon, "Home", false)],
            await Store(alice).ListAsync(default));
        Assert.Equal(new SavedWeatherPlace(oregon, null, true), Assert.Single(await Store(bob).ListAsync(default)));

        Assert.True(await Store(alice).RemoveAsync(maine.Id, default));
        Assert.Equal(new SavedWeatherPlace(oregon, "Home", false), Assert.Single(await Store(alice).ListAsync(default)));
        Assert.True(Assert.Single(await Store(bob).ListAsync(default)).IsDefault);
    }

    [PostgresFact]
    public async Task UnitPreferenceIsPrivateAndDefaultsToCelsius()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, new FakeTimeProvider());
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        WeatherPlaceStore Store(Guid owner) => new(new OwnerContexts(factory).For(owner));

        Assert.Equal(TemperatureUnit.Celsius, await Store(alice).ReadUnitAsync(default));
        Assert.True(await Store(alice).SetUnitAsync(TemperatureUnit.Fahrenheit, default));
        Assert.False(await Store(alice).SetUnitAsync(TemperatureUnit.Fahrenheit, default));
        Assert.Equal(TemperatureUnit.Fahrenheit, await Store(alice).ReadUnitAsync(default));
        Assert.Equal(TemperatureUnit.Celsius, await Store(bob).ReadUnitAsync(default));

        Assert.True(await Store(alice).SetUnitAsync(TemperatureUnit.Celsius, default));
        Assert.Equal(TemperatureUnit.Celsius, await Store(alice).ReadUnitAsync(default));
    }
}
