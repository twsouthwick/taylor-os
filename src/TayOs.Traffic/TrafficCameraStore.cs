using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Traffic;

/// <summary>One user's saved cameras, which the Traffic owner link creates for the user it opens.</summary>
internal sealed class TrafficCameraStore(ITayOsUser user, IOwnerChangePublisher changes) : ITrafficCameras
{
    public async Task<IReadOnlyList<SavedTrafficCamera>> ListAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.TrafficCameras.AsNoTracking().OrderBy(camera => camera.Id)
            .Select(camera => new SavedTrafficCamera(camera.Id, camera.Source, camera.CameraId, camera.Name)
                { ResumeRequired = camera.ResumeRequired })
            .ToListAsync(ct);
    }

    public async Task<(AddTrafficCameraResult Outcome, long? Id)> AddAsync(string source, TrafficCameraListing camera, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > SavedTrafficCamera.MaxSourceLength)
            throw new ArgumentException("The camera source is invalid.", nameof(source));
        if (!camera.IsValid)
            throw new ArgumentException("The selected camera is invalid.", nameof(camera));

        var row = new TrafficCameraRow { Source = source, CameraId = camera.CameraId, Name = camera.Name.Trim() };
        var result = await ChangeAsync(async db =>
        {
            if (await db.TrafficCameras.AnyAsync(saved => saved.Source == source && saved.CameraId == camera.CameraId, ct))
                return AddTrafficCameraResult.AlreadySaved;
            if (await db.TrafficCameras.CountAsync(ct) >= ITrafficCameras.MaxCameras)
                return AddTrafficCameraResult.LimitReached;

            db.TrafficCameras.Add(row);
            return AddTrafficCameraResult.Added;
        }, ct);
        if (result == AddTrafficCameraResult.Added)
            changes.Publish(user.Id, ITrafficCameras.Changed);
        return (result, result == AddTrafficCameraResult.Added ? row.Id : null);
    }

    public async Task<bool> RemoveAsync(long id, CancellationToken ct)
    {
        var removed = await ChangeAsync(async db =>
        {
            var camera = await db.TrafficCameras.SingleOrDefaultAsync(camera => camera.Id == id, ct);
            if (camera is null) return false;
            db.TrafficCameras.Remove(camera);
            return true;
        }, ct);
        if (removed)
            changes.Publish(user.Id, ITrafficCameras.Changed);
        return removed;
    }

    public async Task<bool> ResumeAsync(long id, CancellationToken ct)
    {
        var resumed = await ChangeAsync(async db =>
        {
            var camera = await db.TrafficCameras.SingleOrDefaultAsync(camera => camera.Id == id && camera.ResumeRequired, ct);
            if (camera is null) return false;
            camera.ResumeRequired = false;
            return true;
        }, ct);
        if (resumed)
            changes.Publish(user.Id, ITrafficCameras.Changed);
        return resumed;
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
