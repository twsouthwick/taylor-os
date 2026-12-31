using TayOs.Testing.Plugin;

namespace TayOs.Tests.Unit;

/// <summary>Synthetic sources only <paramref name="owner"/> can list and read, recording each grant check and read.</summary>
internal sealed class TestSources(Guid owner, params AgentToolResource[] resources) : ITestAgentReadSource
{
    public Guid Owner => owner;

    /// <summary>The grant revision each source resolves to, or null when access was revoked.</summary>
    public Guid? Revision { get; set; } = Guid.NewGuid();

    /// <summary>Grant revisions that replace <see cref="Revision"/> for single sources.</summary>
    public Dictionary<AgentToolResource, Guid?> Revisions { get; } = [];

    /// <summary>Listed source values the owner sees but can't choose.</summary>
    public HashSet<string> Disabled { get; } = [];
    public List<(Guid Owner, AgentToolResource Resource)> Resolutions { get; } = [];
    public List<(Guid Owner, AgentToolResource Resource)> Reads { get; } = [];

    /// <summary>The data-use policy of each account source's connected account; others are unrestricted.</summary>
    public Dictionary<string, AccountDataUse> DataUse { get; } = [];

    /// <summary>The aliases of the account sources, which the owner's user binds as connected accounts.</summary>
    public IEnumerable<string> AccountAliases => resources.OfType<IAccountSourceResource>().Select(source => source.AccountAlias).Distinct();

    /// <summary>The text each read returns.</summary>
    public string Excerpt { get; set; } = "Synthetic excerpt.";

    /// <summary>Runs before each read returns, such as to revoke access or advance time mid-read.</summary>
    public Func<CancellationToken, Task>? DuringRead { get; set; }

    /// <summary>Runs before each grant check returns, such as to stall or fail it.</summary>
    public Func<AgentToolResource, CancellationToken, Task>? DuringResolve { get; set; }

    /// <summary>The value a tool selection uses to name <paramref name="resource"/>.</summary>
    public static string Value(AgentToolResource resource) => resource switch
    {
        AgentFeedResource feed => feed.FeedId.ToString(),
        AgentAccountResource account => account.Alias,
        TestAgentTools.NamedResource named => named.Key,
        _ => throw new ArgumentOutOfRangeException(nameof(resource))
    };

    public async Task<string> ReadAsync(Guid reader, AgentToolResource resource, CancellationToken ct)
    {
        Reads.Add((reader, resource));
        if (DuringRead is { } during)
        {
            await during(ct);
        }
        return Excerpt;
    }

    public IReadOnlyList<AgentToolScopeOption> List(Guid reader, Type resourceType) =>
        reader == owner ? [.. resources.Where(resource => resource.GetType() == resourceType)
            .Select(resource => new AgentToolScopeOption(Value(resource), "Synthetic source", Disabled.Contains(Value(resource))))] : [];

    public async Task<Guid?> ReadRevisionAsync(Guid reader, AgentToolResource resource, CancellationToken ct)
    {
        var selected = resources.Contains(resource);
        if (selected)
        {
            Resolutions.Add((reader, resource));
        }
        if (DuringResolve is { } during)
        {
            await during(resource, ct);
        }
        return reader == owner && selected ? Revisions.GetValueOrDefault(resource, Revision) : null;
    }
}
