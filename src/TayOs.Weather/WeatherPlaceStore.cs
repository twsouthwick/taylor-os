using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Weather;

internal sealed class WeatherPlaceStore(IUserDbContextFactory contexts) : IWeatherPlaces
{
    public async Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.WeatherPlaces.AsNoTracking().OrderByDescending(place => place.IsDefault)
            .ThenBy(place => place.Label ?? place.City).ThenBy(place => place.Id)
            .Select(place => new SavedWeatherPlace(new WeatherLocation(place.Id, place.City, place.Region,
                place.Country, place.Latitude, place.Longitude), place.Label, place.IsDefault))
            .ToListAsync(ct);
    }

    public Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct)
    {
        if (!location.IsValid)
            throw new ArgumentException("The selected weather location is invalid.", nameof(location));

        return ChangeAsync(async db =>
        {
            if (await db.WeatherPlaces.AnyAsync(place => place.Id == location.Id, ct))
                return SaveWeatherPlaceResult.AlreadySaved;
            if (await db.WeatherPlaces.CountAsync(ct) >= IWeatherPlaces.MaxPlaces)
                return SaveWeatherPlaceResult.LimitReached;

            db.WeatherPlaces.Add(new()
            {
                Id = location.Id, City = location.City, Region = location.Region, Country = location.Country,
                Latitude = location.Latitude, Longitude = location.Longitude,
            });
            return SaveWeatherPlaceResult.Saved;
        }, ct);
    }

    public Task<bool> RenameAsync(long id, string label, CancellationToken ct)
    {
        label = label.Trim();
        if (label.Length > SavedWeatherPlace.MaxLabelLength)
            throw new ArgumentException("The weather place label is too long.", nameof(label));

        return ChangePlaceAsync(id, (_, place) =>
        {
            place.Label = label.Length > 0 ? label : null;
            return Task.CompletedTask;
        }, ct);
    }

    public Task<bool> RemoveAsync(long id, CancellationToken ct) => ChangePlaceAsync(id, (db, place) =>
    {
        db.WeatherPlaces.Remove(place);
        return Task.CompletedTask;
    }, ct);

    public Task<bool> SetDefaultAsync(long id, CancellationToken ct) => ChangePlaceAsync(id, async (db, place) =>
    {
        if (place.IsDefault) return;

        // Clear the previous default first so the unique partial index is never violated.
        await db.WeatherPlaces.Where(other => other.IsDefault)
            .ExecuteUpdateAsync(setters => setters.SetProperty(other => other.IsDefault, false), ct);
        place.IsDefault = true;
    }, ct);

    public async Task<TemperatureUnit> ReadUnitAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.WeatherPreferences.AsNoTracking().Select(preference => (TemperatureUnit?)preference.Unit)
            .SingleOrDefaultAsync(ct) ?? TemperatureUnit.Celsius;
    }

    public Task<bool> SetUnitAsync(TemperatureUnit unit, CancellationToken ct)
    {
        if (!Enum.IsDefined(unit))
            throw new ArgumentOutOfRangeException(nameof(unit));

        return ChangeAsync(async db =>
        {
            var preference = await db.WeatherPreferences.SingleOrDefaultAsync(ct);
            if (preference?.Unit == unit) return false;
            if (preference is null)
                db.WeatherPreferences.Add(new() { Unit = unit });
            else
                preference.Unit = unit;
            return true;
        }, ct);
    }

    private Task<bool> ChangePlaceAsync(long id, Func<TayOsDbContextBase, WeatherPlaceRow, Task> change, CancellationToken ct) =>
        ChangeAsync(async db =>
        {
            var place = await db.WeatherPlaces.SingleOrDefaultAsync(place => place.Id == id, ct);
            if (place is null) return false;
            await change(db, place);
            return true;
        }, ct);

    /// <summary>Runs <paramref name="change"/> under the owner lock and commits it.</summary>
    private async Task<T> ChangeAsync<T>(Func<TayOsDbContextBase, Task<T>> change, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        var result = await change(db);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }
}

internal static class WeatherPlaceStoreRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddWeatherPlaces()
        {
            builder.Builder.Services.TryAddScoped<IWeatherPlaces, WeatherPlaceStore>();
            return builder;
        }
    }
}
