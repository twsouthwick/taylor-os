using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Traffic;

/// <summary>One user's Traffic choices, which the Traffic owner link creates for the user it opens.</summary>
internal sealed class TrafficPreferenceStore(ITayOsUser user, IOwnerChangePublisher changes) : ITrafficPreferences
{
    public async Task<bool> ReadNearbyResortCamerasAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.TrafficPreferences.AsNoTracking().AnyAsync(preference => preference.NearbyResortCameras, ct);
    }

    public async Task SetNearbyResortCamerasAsync(bool show, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockOwnerAsync(ct);
        var preference = await db.TrafficPreferences.SingleOrDefaultAsync(ct);
        if (preference is null && !show)
            return;
        if (preference is null)
            db.TrafficPreferences.Add(new() { NearbyResortCameras = show });
        else if (preference.NearbyResortCameras == show)
            return;
        else
            preference.NearbyResortCameras = show;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        changes.Publish(user.Id, ITrafficPreferences.Changed);
    }
}
