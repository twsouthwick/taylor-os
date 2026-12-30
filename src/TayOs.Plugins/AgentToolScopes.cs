using TayOs.Services;

namespace TayOs.Plugins;

public sealed record AgentToolScopeOption(string Value, string Label, bool Disabled = false);

/// <summary>A keyed user feature that describes and authorizes sources for the user it was bound to.</summary>
public abstract class AgentToolScopeProvider
{
    private protected AgentToolScopeProvider() { }

    public abstract Type ResourceType { get; }
    public abstract string ScopeLabel { get; }
    public virtual string? ToolLabel => null;
    public virtual string Missing => "Check the source key and its permissions.";

    /// <summary>Trusted, owner-facing guidance when an approved source becomes unavailable at run time.</summary>
    public virtual string? AccessChangedGuidance => null;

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
    extension(ITayOsUser user)
    {
        /// <summary>Sets a scope from its owner link, creating it on the first lookup for this resource type.</summary>
        public void SetAgentToolScope<TResource>(Func<AgentToolScopeProvider<TResource>> create)
            where TResource : AgentToolResource
        {
            ArgumentNullException.ThrowIfNull(create);
            user.Features.SetKeyed(Key(typeof(TResource)), new Lazy<AgentToolScopeProvider>(create));
        }

        /// <summary>Gets this user's scope for the tool's resource type, if its owner link supplied one.</summary>
        public AgentToolScopeProvider? GetAgentToolScope(Type resourceType) =>
            user.Features.GetKeyed<Lazy<AgentToolScopeProvider>>(Key(resourceType))?.Value;
    }

    private static string Key(Type resourceType) => resourceType.AssemblyQualifiedName
        ?? throw new ArgumentException("The scope requires a named resource type.", nameof(resourceType));
}
