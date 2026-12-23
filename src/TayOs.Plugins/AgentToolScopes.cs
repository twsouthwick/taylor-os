using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Plugins;

public sealed record AgentToolScopeOption(string Value, string Label, bool Disabled = false);

/// <summary>Describes and authorizes sources in the current owner's scope.</summary>
public abstract class AgentToolScopeProvider
{
    private protected AgentToolScopeProvider() { }

    public abstract Type ResourceType { get; }
    public abstract string ScopeLabel { get; }
    public virtual string? ToolLabel => null;
    public virtual string Missing => "Check the source key and its permissions.";

    /// <summary>Accept a source key instead of presenting listed options. This does not determine the saved target format.</summary>
    public virtual bool IsNamed => false;
    public virtual Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AgentToolScopeOption>>([]);

    public abstract Task<AgentToolResourceGrant<AgentToolResource>?> ResolveResourceAsync(Guid ownerId, string value, CancellationToken ct);
    public abstract string DescribeResource(AgentToolResource resource);
}

public abstract class AgentToolScopeProvider<TResource> : AgentToolScopeProvider where TResource : AgentToolResource
{
    public sealed override Type ResourceType => typeof(TResource);

    /// <summary>Resolve only the selected value for this owner, returning null when access is denied.</summary>
    public abstract Task<AgentToolResourceGrant<TResource>?> ResolveAsync(Guid ownerId, string value, CancellationToken ct);
    public abstract string Describe(TResource resource);

    public sealed override async Task<AgentToolResourceGrant<AgentToolResource>?> ResolveResourceAsync(
        Guid ownerId, string value, CancellationToken ct) =>
        await ResolveAsync(ownerId, value, ct) is { Resource: { } resource } grant
            ? new(resource, grant.Revision) { SelectionRevision = grant.SelectionRevision } : null;

    public sealed override string DescribeResource(AgentToolResource resource) => resource is TResource exact
        ? Describe(exact) : throw new AgentToolContractException("The tool requires a different source scope.");
}

public static class AgentToolScopeExtensions
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddAgentToolScope<TResource, TProvider>()
            where TResource : AgentToolResource where TProvider : AgentToolScopeProvider<TResource>
        {
            builder.Builder.Services.TryAddKeyedScoped<AgentToolScopeProvider, TProvider>(typeof(TResource));
            return builder;
        }
    }
}
