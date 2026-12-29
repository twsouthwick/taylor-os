using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Weather;

/// <summary>One user's saved places and unit, which the Weather owner link creates for the user it opens.</summary>
internal sealed class WeatherPlaceStore(ITayOsUser user, IOwnerChangePublisher changes) : IWeatherPlaces
{
    /// <summary>Published after a saved place is added, renamed, removed or made the default, so place hosts are rebuilt.</summary>
    internal static ChangeTopic PlacesChanged { get; } = new("weather.places");

    public async Task<IReadOnlyList<SavedWeatherPlace>> ListAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.WeatherPlaces.AsNoTracking().OrderByDescending(place => place.IsDefault)
            .ThenBy(place => place.Label ?? place.City).ThenBy(place => place.Id)
            .Select(place => new SavedWeatherPlace(new WeatherLocation(place.Id, place.City, place.Region,
                place.Country, place.Latitude, place.Longitude), place.Label, place.IsDefault)
                { ResumeRequired = place.ResumeRequired, Revision = place.Revision })
            .ToListAsync(ct);
    }

    public async Task<bool> CanReadAsync(long id, bool requireForecast, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.WeatherPlaces.AnyAsync(place => place.Id == id && (!requireForecast || !place.ResumeRequired), ct);
    }

    public Task<SaveWeatherPlaceResult> SaveAsync(WeatherLocation location, CancellationToken ct)
    {
        if (!location.IsValid)
            throw new ArgumentException("The selected weather location is invalid.", nameof(location));

        return ChangePlacesAsync(async db =>
        {
            if (await db.WeatherPlaces.AnyAsync(place => place.Id == location.Id, ct))
                return SaveWeatherPlaceResult.AlreadySaved;
            if (await db.WeatherPlaces.CountAsync(ct) >= IWeatherPlaces.MaxPlaces)
                return SaveWeatherPlaceResult.LimitReached;

            var isDefault = !await db.WeatherPlaces.AnyAsync(place => place.IsDefault, ct);
            db.WeatherPlaces.Add(new()
            {
                Id = location.Id, City = location.City, Region = location.Region, Country = location.Country,
                Latitude = location.Latitude, Longitude = location.Longitude,
                IsDefault = isDefault, Revision = Guid.NewGuid(),
            });
            return isDefault ? SaveWeatherPlaceResult.SavedAsDefault : SaveWeatherPlaceResult.Saved;
        }, result => result is SaveWeatherPlaceResult.Saved or SaveWeatherPlaceResult.SavedAsDefault, ct);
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

    public Task<bool> ResumeAsync(long id, CancellationToken ct) => ChangePlacesAsync(async db =>
    {
        var place = await db.WeatherPlaces.SingleOrDefaultAsync(place => place.Id == id && place.ResumeRequired, ct);
        if (place is null) return false;
        place.ResumeRequired = false;
        place.Revision = Guid.NewGuid();
        return true;
    }, changed => changed, ct);

    public Task<bool> SetDefaultAsync(long id, CancellationToken ct) => ChangePlaceAsync(id, async (db, place) =>
    {
        if (place.IsDefault) return;

        // Clear the previous default first so the unique partial index is never violated.
        await db.WeatherPlaces.Where(other => other.IsDefault)
            .ExecuteUpdateAsync(setters => setters.SetProperty(other => other.IsDefault, false), ct);
        place.IsDefault = true;
    }, ct);

    public async Task<TemperatureUnit?> ReadUnitAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.WeatherPreferences.AsNoTracking().Select(preference => (TemperatureUnit?)preference.Unit)
            .SingleOrDefaultAsync(ct);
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
        ChangePlacesAsync(async db =>
        {
            var place = await db.WeatherPlaces.SingleOrDefaultAsync(place => place.Id == id, ct);
            if (place is null) return false;
            await change(db, place);
            return true;
        }, changed => changed, ct);

    /// <summary>Commits <paramref name="change"/> and, when <paramref name="changed"/> holds for its result, tells the owner's scopes.</summary>
    private async Task<T> ChangePlacesAsync<T>(Func<TayOsDbContextBase, Task<T>> change, Func<T, bool> changed, CancellationToken ct)
    {
        var result = await ChangeAsync(change, ct);
        if (changed(result))
            changes.Publish(user.Id, PlacesChanged);
        return result;
    }

    /// <summary>Runs <paramref name="change"/> under the owner lock and commits it.</summary>
    private async Task<T> ChangeAsync<T>(Func<TayOsDbContextBase, Task<T>> change, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        var result = await change(db);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }
}
