using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Agents;

/// <summary>Marks a user who has agent runs, private agent definitions or agent schedules.</summary>
internal sealed class OwnerAgentWorkLink(IServiceProvider services) : UserPresenceLink<OwnerAgentWork>(services)
{
    private static readonly ChangeTopic[] WorkTopics = [ChangeTopic.Jobs, ChangeTopic.AgentDefinitions, ChangeTopic.AgentSchedules];

    protected override IReadOnlyList<ChangeTopic> Topics => WorkTopics;
    protected override OwnerAgentWork Marker => OwnerAgentWork.Instance;

    protected override async Task<bool> HasAsync(IServiceProvider services, CancellationToken ct)
    {
        var kinds = services.GetRequiredService<AgentWorkflows>().RunKinds;
        await using var db = await services.GetRequiredService<IUserDbContextFactory>().CreateDbContextAsync(ct);
        return await services.GetRequiredService<IJobStateStore>().Query(db).AnyAsync(job => kinds.Contains(job.Kind), ct)
            || await db.PrivateAgentDefinitions.AnyAsync(ct)
            || await db.AgentSchedules.AnyAsync(ct);
    }
}
