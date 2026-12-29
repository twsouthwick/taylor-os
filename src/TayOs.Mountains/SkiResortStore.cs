using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Mountains;

/// <summary>One user's saved resorts, which the Mountains owner link creates for the user it opens.</summary>
internal sealed class SkiResortStore(ITayOsUser user, IOwnerChangePublisher changes) : ISkiResorts
{
    public async Task<IReadOnlyList<SavedSkiResort>> ListAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var rows = await db.SkiResorts.AsNoTracking().OrderBy(resort => resort.Id).ToListAsync(ct);
        return [.. rows.Select(row => new SavedSkiResort(row.Id, row.Name, row.Latitude, row.Longitude, row.Elevation,
            row.Link is { } link ? new Uri(link, UriKind.Absolute) : null))];
    }

    public async Task<(AddSkiResortResult Outcome, long? Id)> AddAsync(NewSkiResort resort, CancellationToken ct)
    {
        if (!resort.IsValid)
            throw new ArgumentException("The ski resort is invalid.", nameof(resort));

        var row = new SkiResortRow
        {
            Name = resort.Name.Trim(), Latitude = resort.Latitude, Longitude = resort.Longitude,
            Elevation = resort.Elevation, Link = resort.Link?.AbsoluteUri,
        };
        var result = await ChangeAsync(async db =>
        {
            if (await db.SkiResorts.CountAsync(ct) >= ISkiResorts.MaxResorts)
                return AddSkiResortResult.LimitReached;
            db.SkiResorts.Add(row);
            return AddSkiResortResult.Added;
        }, ct);
        if (result == AddSkiResortResult.Added)
            changes.Publish(user.Id, ISkiResorts.Resort(row.Id));
        return (result, result == AddSkiResortResult.Added ? row.Id : null);
    }

    public Task<bool> RenameAsync(long id, string name, CancellationToken ct)
    {
        if (!SkiResortRules.IsValidName(name))
            throw new ArgumentException("The resort name must be 1 to 80 characters.", nameof(name));

        name = name.Trim();
        return ChangeResortAsync(id, (_, resort) => resort.Name = name, ct);
    }

    public Task<bool> RemoveAsync(long id, CancellationToken ct) =>
        ChangeResortAsync(id, (db, resort) => db.SkiResorts.Remove(resort), ct);

    private async Task<bool> ChangeResortAsync(long id, Action<TayOsDbContextBase, SkiResortRow> change, CancellationToken ct)
    {
        var changed = await ChangeAsync(async db =>
        {
            var resort = await db.SkiResorts.SingleOrDefaultAsync(resort => resort.Id == id, ct);
            if (resort is null) return false;
            change(db, resort);
            return true;
        }, ct);
        if (changed)
            changes.Publish(user.Id, ISkiResorts.Resort(id));
        return changed;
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
