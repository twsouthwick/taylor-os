namespace TayOs.Services.Agents;

/// <summary>
/// One saved revision of a private agent. The Agents module protects <see cref="ProtectedConfiguration"/>; stores keep it
/// opaque.
/// </summary>
/// <param name="CurrentRevision">The agent's current revision, which can be newer than <paramref name="Revision"/>.</param>
public sealed record PrivateAgentRevisionRow(Guid AgentId, int Revision, int CurrentRevision, bool Archived,
    string ProtectedConfiguration);

public readonly record struct PrivateAgentRevisionKey(Guid AgentId, int Revision);

/// <summary>Reads one user's private agents, within a store read or write.</summary>
public interface IPrivateAgentReader
{
    /// <summary>Each agent's current revision, active agents first, then by agent ID.</summary>
    Task<IReadOnlyList<PrivateAgentRevisionRow>> ListCurrentAsync(bool activeOnly, CancellationToken ct);

    /// <summary>The current revision of an agent that isn't archived, or null.</summary>
    Task<PrivateAgentRevisionRow?> FindActiveAsync(Guid agentId, CancellationToken ct);

    /// <summary>The saved revisions among <paramref name="keys"/>, archived agents included.</summary>
    Task<IReadOnlyList<PrivateAgentRevisionRow>> ReadRevisionsAsync(IReadOnlyCollection<PrivateAgentRevisionKey> keys,
        CancellationToken ct);
}

/// <summary>A change to one private agent, saved by <see cref="IPrivateAgentStore.WriteAsync"/>.</summary>
public abstract record PrivateAgentChange(Guid AgentId);

/// <summary>Adds a revision and makes it current, adding the agent if it's new.</summary>
public sealed record SavePrivateAgentRevision(Guid AgentId, int Revision, string ProtectedConfiguration)
    : PrivateAgentChange(AgentId);

public sealed record ArchivePrivateAgent(Guid AgentId) : PrivateAgentChange(AgentId);

/// <summary>The private agents of the user each call names.</summary>
public interface IPrivateAgentStore
{
    /// <summary>Runs <paramref name="read"/> over the user's agents.</summary>
    Task<T> ReadAsync<T>(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<T>> read, CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="change"/> under the owner lock that queue admission also takes, with a reader over the locked
    /// state, then saves the change it returns, if any. An exception from <paramref name="change"/> saves nothing.
    /// </summary>
    Task WriteAsync(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<PrivateAgentChange?>> change,
        CancellationToken ct);
}

/// <summary>The built-in agent IDs each user hid from their list.</summary>
public interface IHiddenBuiltInAgentStore
{
    Task<IReadOnlySet<string>> ListAsync(ITayOsUser user, CancellationToken ct);

    /// <summary>Hides or shows a built-in agent. Returns false when it was already in that state.</summary>
    Task<bool> SetHiddenAsync(ITayOsUser user, string agentId, bool hidden, CancellationToken ct);
}
