using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Agents;

internal readonly record struct AgentSourceRevision(Guid Grant, Guid Selection = default);

internal interface IAgentSourceAccess
{
    Task<AgentToolResourceGrant<AgentToolResource>?> ReadRevisionAsync(AgentToolScopeProvider scope, ITayOsUser user,
        AgentRunTarget target, CancellationToken ct);
}

internal sealed class AgentSourceAccess : IAgentSourceAccess
{
    public async Task<AgentToolResourceGrant<AgentToolResource>?> ReadRevisionAsync(AgentToolScopeProvider scope, ITayOsUser user,
        AgentRunTarget target, CancellationToken ct)
    {
        var expected = AgentTargetValues.Resource(target);
        var usesNamedTarget = AgentTargetValues.UsesNamedTarget(scope.ResourceType);
        if (usesNamedTarget ? target is not AgentNamedTarget : expected?.GetType() != scope.ResourceType)
        {
            return null;
        }
        var grant = await scope.ResolveResourceAsync(user.Id, AgentTargetValues.Value(target), ct);
        if (grant is null || grant.Resource.GetType() != scope.ResourceType
            || !(usesNamedTarget ? grant.Revision != Guid.Empty : grant.Resource == expected))
        {
            return null;
        }
        // A display-only account never reaches the model, whichever scope resolved it.
        return grant.Resource is not IAccountSourceResource source
            || (await user.ReadAccountAsync(source.AccountAlias, ct))?.DataUse.AllowsSelectedUse == true ? grant : null;
    }
}

// The persisted target variants and their picker values are a compatibility boundary, not a provider registry.
internal static class AgentTargetValues
{
    internal static bool UsesNamedTarget(Type resourceType) =>
        resourceType != typeof(AgentOwnerResource) && resourceType != typeof(AgentAccountResource)
        && resourceType != typeof(AgentCalendarResource) && resourceType != typeof(AgentFeedResource);

    internal static AgentToolResource? Resource(AgentRunTarget target) => target switch
    {
        AgentOwnerTarget => new AgentOwnerResource(),
        AgentAccountTarget account => new AgentAccountResource(account.Alias),
        AgentCalendarTarget calendar => new AgentCalendarResource(calendar.AccountAlias, calendar.CalendarId),
        AgentFeedTarget feed => new AgentFeedResource(feed.FeedId),
        _ => null
    };

    internal static string Value(AgentRunTarget target) => target switch
    {
        AgentOwnerTarget => "owner",
        AgentFeedTarget feed => feed.FeedId.ToString(),
        AgentAccountTarget account => account.Alias,
        AgentCalendarTarget calendar => JsonSerializer.Serialize(calendar),
        AgentNamedTarget named => named.Key,
        _ => throw new InvalidOperationException("Unknown agent source kind.")
    };

    internal static AgentRunTarget? Parse(Type resourceType, string value)
    {
        if (resourceType == typeof(AgentOwnerResource)) return value == "owner" ? new AgentOwnerTarget() : null;
        if (resourceType == typeof(AgentAccountResource)) return new AgentAccountTarget(value);
        if (resourceType == typeof(AgentFeedResource)) return Guid.TryParse(value, out var feed) ? new AgentFeedTarget(feed) : null;
        if (resourceType == typeof(AgentCalendarResource))
        {
            try
            {
                return JsonSerializer.Deserialize<AgentCalendarTarget>(value);
            }
            catch (JsonException)
            {
                return null;
            }
        }
        return new AgentNamedTarget(value);
    }
}

internal sealed class AgentOwnerScope(ITayOsUser user) : AgentToolScopeProvider<AgentOwnerResource>
{
    public override string ScopeLabel => "My Taylor OS data";

    public override Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AgentToolScopeOption>>([new("owner", ScopeLabel)]);

    public override Task<AgentToolResourceGrant<AgentOwnerResource>?> ResolveAsync(Guid ownerId, string value, CancellationToken ct) =>
        Task.FromResult<AgentToolResourceGrant<AgentOwnerResource>?>(
            ownerId == user.Id && value == "owner" ? new(new(), Guid.Empty) : null);

    public override string Describe(AgentOwnerResource resource) => "Owner data";
}

internal static class AgentSourceAccessRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddAgentSourceAccess()
        {
            builder.Builder.Services.TryAddScoped<IAgentSourceAccess, AgentSourceAccess>();
            return builder;
        }
    }
}
