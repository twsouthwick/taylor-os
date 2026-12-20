namespace TayOs.Components.Panes.AgentRuns;

public interface IBuiltInAgentsPaneSource
{
    Task<BuiltInAgentsPage> LoadAsync(CancellationToken ct);
    Task<BuiltInAgentStart> StartAsync(string id, string version, IReadOnlyDictionary<string, string> selections,
        bool approved, CancellationToken ct);
}

public sealed record BuiltInAgentsPage(IReadOnlyList<BuiltInAgentCard> Agents, string? RunBlocked);

public sealed record BuiltInAgentCard(string Id, string Version, string Title, string Description,
    IReadOnlyList<BuiltInSourceChoice> Sources, int MinimumSources)
{
    public bool StartsOutsideCatalog { get; init; }
}

public sealed record BuiltInSourceChoice(string Id, string Label, string Description, bool Required,
    IReadOnlyList<BuiltInSourceOption> Options, string? EmptyHint = null, bool IsNamed = false);

public sealed record BuiltInSourceOption(string Value, string Label)
{
    public bool Disabled { get; init; }
}

public sealed record BuiltInAgentStart(Guid? RunId, string? Error);
