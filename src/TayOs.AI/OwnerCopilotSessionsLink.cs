using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Ai;

/// <summary>Marks a user who has a running or retained Copilot session. Sessions start and end with their jobs.</summary>
internal sealed class OwnerCopilotSessionsLink(IServiceProvider services) : UserPresenceLink<OwnerCopilotSessions>(services)
{
    private static readonly ChangeTopic[] SessionTopics = [ChangeTopic.Jobs];

    protected override IReadOnlyList<ChangeTopic> Topics => SessionTopics;
    protected override OwnerCopilotSessions Marker => OwnerCopilotSessions.Instance;

    protected override async Task<bool> HasAsync(IServiceProvider services, CancellationToken ct)
    {
        await using var db = await services.GetRequiredService<IUserDbContextFactory>().CreateDbContextAsync(ct);
        return await db.CopilotSessions.AnyAsync(ct);
    }
}
