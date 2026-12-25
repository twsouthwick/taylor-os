using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Jobs;

/// <summary>Marks a user who has any job in the queue, including retained finished jobs.</summary>
internal sealed class OwnerJobsLink(IServiceProvider services) : UserPresenceLink<OwnerJobs>(services)
{
    private static readonly ChangeTopic[] JobTopics = [ChangeTopic.Jobs];

    protected override IReadOnlyList<ChangeTopic> Topics => JobTopics;
    protected override OwnerJobs Marker => OwnerJobs.Instance;

    protected override async Task<bool> HasAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var db = await services.GetRequiredService<IUserDbContextFactory>().CreateDbContextAsync(ct);
        return await db.Jobs.AnyAsync(ct);
    }
}
