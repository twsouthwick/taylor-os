namespace TayOs.Components.Panes.AgentRuns;

public interface IPrivateAgentsPaneSource
{
    Task<PrivateAgentsPage> LoadAsync(CancellationToken ct);
    Task<PrivateAgentDraft> PrepareCopyAsync(BuiltInAgentCopy copy, CancellationToken ct);
    Task SaveAsync(PrivateAgentDraft draft, CancellationToken ct);
    Task ArchiveAsync(Guid id, int revision, CancellationToken ct);
    Task<Guid> StartAsync(Guid id, int revision, bool approved, CancellationToken ct);
}

public sealed record BuiltInAgentCopy(string Id, string Version, IReadOnlyDictionary<string, string> Sources);

public sealed record PrivateAgentsPage(IReadOnlyList<PrivateAgentCard> Agents, IReadOnlyList<PrivateAgentToolChoice> Tools,
    string? RunBlocked);

public sealed record PrivateAgentCard(PrivateAgentDraft Draft, bool Archived, IReadOnlyList<string> UnavailableTools);

public sealed record PrivateAgentDraft(Guid? Id, int? Revision, string Title, string Instructions, IReadOnlyList<PrivateAgentToolDraft> Tools)
{
    /// <summary>Whether runs ask for an Adaptive Card result instead of plain text.</summary>
    public bool CardOutput { get; init; }
}

public sealed record PrivateAgentToolDraft(string Id, bool Required, string? Source);

public sealed record PrivateAgentToolChoice(string Id, string Label, string Description, string Scope,
    IReadOnlyList<BuiltInSourceOption> Options, bool IsNamed, string? EmptyHint);

public sealed class PrivateAgentPaneException(string message) : Exception(message);
