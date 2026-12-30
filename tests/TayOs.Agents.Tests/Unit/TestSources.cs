using TayOs.Testing.Plugin;

namespace TayOs.Tests.Unit;

/// <summary>Synthetic sources only <paramref name="owner"/> can list and read, recording each grant check and read.</summary>
internal sealed class TestSources(Guid owner, params AgentRunTarget[] targets) : ITestAgentReadSource
{
    /// <summary>The grant revision each source resolves to, or null when access was revoked.</summary>
    public Guid? Revision { get; set; } = Guid.NewGuid();
    public List<(Guid Owner, AgentRunTarget Target)> Resolutions { get; } = [];
    public List<Guid> Reads { get; } = [];

    public Task<string> ReadAsync(Guid reader, AgentToolResource resource, CancellationToken ct)
    {
        Reads.Add(reader);
        return Task.FromResult("Synthetic excerpt.");
    }

    public IReadOnlyList<AgentToolScopeOption> List(Guid reader, Type resourceType) =>
        reader == owner ? [.. targets.Where(target => AgentTargetValues.Resource(target)?.GetType() == resourceType)
            .Select(target => new AgentToolScopeOption(AgentTargetValues.Value(target), "Synthetic source"))] : [];

    public Task<Guid?> ReadRevisionAsync(Guid reader, AgentToolResource resource, CancellationToken ct)
    {
        var selected = targets.FirstOrDefault(target => AgentTargetValues.Resource(target) == resource);
        if (selected is not null)
        {
            Resolutions.Add((reader, selected));
        }
        return Task.FromResult(reader == owner && selected is not null ? Revision : null);
    }
}
