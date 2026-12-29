using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Traffic;

/// <summary>Marks a user who has saved any traffic camera, including paused ones.</summary>
internal sealed class OwnerTrafficCamerasLink : UserPresenceLink<OwnerTrafficCameras>
{
    private static readonly ChangeTopic[] CameraTopics = [ITrafficCameras.Changed];

    protected override IReadOnlyList<ChangeTopic> Topics => CameraTopics;
    protected override OwnerTrafficCameras Marker => OwnerTrafficCameras.Instance;

    protected override async Task<bool> HasAsync(ITayOsUser user, IServiceProvider services, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.TrafficCameras.AnyAsync(ct);
    }
}
