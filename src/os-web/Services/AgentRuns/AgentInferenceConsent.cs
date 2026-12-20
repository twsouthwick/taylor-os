using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;

namespace TayOs.Services.AgentRuns;

internal interface IAgentInferenceConsent
{
    Task<Guid?> ReadAsync(CancellationToken ct);
    Task SetAsync(bool enabled, CancellationToken ct);
}

internal sealed class AgentInferenceConsent(IUserDbContextFactory contexts) : IAgentInferenceConsent
{
    internal const string Disclosure =
        "Agent instructions and excerpts, timestamps and references from your selected mail, news and calendars " +
        "are sent to hosted GitHub Copilot. Copilot handles that data under its service terms. Taylor OS does not " +
        "keep a Copilot transcript or tool payloads for these runs. It stores your run configuration and bounded " +
        "final result encrypted with the job; finished jobs expire after 30 days.";

    public async Task<Guid?> ReadAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        return await db.Owners.Where(owner => owner.Id == db.RequiredOwnerId)
            .Select(owner => owner.AgentInferenceConsent).SingleOrDefaultAsync(ct);
    }

    public async Task SetAsync(bool enabled, CancellationToken ct)
    {
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var owner = await db.Owners.SingleAsync(owner => owner.Id == db.RequiredOwnerId, ct);
        owner.AgentInferenceConsent = enabled ? owner.AgentInferenceConsent ?? Guid.NewGuid() : null;
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
    }
}

internal static class AgentInferenceConsentRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddAgentInferenceConsent()
        {
            builder.Builder.Services.TryAddScoped<IAgentInferenceConsent, AgentInferenceConsent>();
            return builder;
        }
    }
}
