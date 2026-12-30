using TayOs.Services;
using TayOs.Services.Agents;

namespace TayOs.Testing.Fakes;

/// <summary>
/// Owner-keyed private agents for unit tests. A semaphore stands in for the owner lock, so a write's change runs alone.
/// </summary>
public sealed class InMemoryPrivateAgentStore : IPrivateAgentStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<Guid, Agent> _agents = [];

    /// <summary>Every owner's saved revisions, with each agent's current revision and archived state.</summary>
    public IReadOnlyList<(Guid OwnerId, PrivateAgentRevisionRow Row)> Rows
    {
        get
        {
            _gate.Wait();
            try
            {
                return [.. _agents.SelectMany(entry => entry.Value.Revisions.Keys.Order().Select(revision =>
                    (entry.Value.OwnerId, new PrivateAgentRevisionRow(entry.Key, revision, entry.Value.Current, entry.Value.Archived,
                        entry.Value.Revisions[revision]))))];
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    public async Task<T> ReadAsync<T>(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<T>> read,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await read(new Reader(this, user.Id), ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task WriteAsync(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<PrivateAgentChange?>> change,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            switch (await change(new Reader(this, user.Id), ct))
            {
                case null:
                    return;
                case SavePrivateAgentRevision save:
                    if (!_agents.TryGetValue(save.AgentId, out var agent))
                    {
                        _agents.Add(save.AgentId, agent = new(user.Id));
                    }
                    else if (agent.OwnerId != user.Id)
                    {
                        throw new InvalidOperationException("Another owner has an agent with this ID.");
                    }
                    if (!agent.Revisions.TryAdd(save.Revision, save.ProtectedConfiguration))
                    {
                        throw new InvalidOperationException("This revision already exists.");
                    }
                    agent.Current = save.Revision;
                    break;
                case ArchivePrivateAgent archive:
                    if (!_agents.TryGetValue(archive.AgentId, out var archived) || archived.OwnerId != user.Id)
                    {
                        throw new InvalidOperationException("The agent doesn't exist.");
                    }
                    archived.Archived = true;
                    break;
                default:
                    throw new NotSupportedException("Unknown private agent change.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class Agent(Guid ownerId)
    {
        public Guid OwnerId => ownerId;
        public Dictionary<int, string> Revisions { get; } = [];
        public int Current { get; set; }
        public bool Archived { get; set; }
    }

    private sealed class Reader(InMemoryPrivateAgentStore store, Guid ownerId) : IPrivateAgentReader
    {
        public Task<IReadOnlyList<PrivateAgentRevisionRow>> ListCurrentAsync(bool activeOnly, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PrivateAgentRevisionRow>>([.. Owned()
                .Where(entry => !activeOnly || !entry.Value.Archived)
                .OrderBy(entry => entry.Value.Archived).ThenBy(entry => entry.Key)
                .Select(entry => Row(entry.Key, entry.Value, entry.Value.Current))]);

        public Task<PrivateAgentRevisionRow?> FindActiveAsync(Guid agentId, CancellationToken ct) =>
            Task.FromResult(store._agents.TryGetValue(agentId, out var agent) && agent.OwnerId == ownerId && !agent.Archived
                ? Row(agentId, agent, agent.Current) : null);

        public Task<IReadOnlyList<PrivateAgentRevisionRow>> ReadRevisionsAsync(IReadOnlyCollection<PrivateAgentRevisionKey> keys,
            CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PrivateAgentRevisionRow>>([.. keys.Distinct()
                .Where(key => store._agents.TryGetValue(key.AgentId, out var agent) && agent.OwnerId == ownerId
                    && agent.Revisions.ContainsKey(key.Revision))
                .Select(key => Row(key.AgentId, store._agents[key.AgentId], key.Revision))]);

        private IEnumerable<KeyValuePair<Guid, Agent>> Owned() => store._agents.Where(entry => entry.Value.OwnerId == ownerId);

        private static PrivateAgentRevisionRow Row(Guid id, Agent agent, int revision) =>
            new(id, revision, agent.Current, agent.Archived, agent.Revisions[revision]);
    }
}

/// <summary>Owner-keyed hidden built-in agents for unit tests.</summary>
public sealed class InMemoryHiddenBuiltInAgentStore : IHiddenBuiltInAgentStore
{
    private readonly Lock _gate = new();
    private readonly HashSet<(Guid OwnerId, string AgentId)> _hidden = [];

    public Task<IReadOnlySet<string>> ListAsync(ITayOsUser user, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlySet<string>>(_hidden.Where(entry => entry.OwnerId == user.Id)
                .Select(entry => entry.AgentId).ToHashSet(StringComparer.Ordinal));
    }

    public Task<bool> SetHiddenAsync(ITayOsUser user, string agentId, bool hidden, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(hidden ? _hidden.Add((user.Id, agentId)) : _hidden.Remove((user.Id, agentId)));
    }
}
