using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Agents;

internal sealed record PrivateAgentTool(string Id, bool Required, AgentRunTarget? Target)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowImages { get; init; }
}

internal sealed record PrivateAgentConfiguration(string Title, string Instructions, PrivateAgentTool[] Tools)
{
    public bool CardOutput { get; init; }
    public PinnedSubagent[] Subagents { get; init; } = [];
}

internal sealed record SavedPrivateAgent(Guid Id, int Revision, bool Archived, PrivateAgentConfiguration Configuration)
{
    internal const string IdPrefix = "private:";
    public string Key => IdPrefix + Id.ToString("N");
    public int CurrentRevision { get; init; } = Revision;

    public AgentDefinitionSnapshot Snapshot() => new(Key,
        Revision.ToString(CultureInfo.InvariantCulture), Configuration.Instructions,
        [.. Configuration.Tools.Where(tool => tool.Target is not null).Select(tool => new AgentRunToolSelection(tool.Id, tool.Target!) { AllowImages = tool.AllowImages })])
    {
        PrivateTitle = Configuration.Title,
        CardOutput = Configuration.CardOutput
    };

    internal static bool TryParseId(string? value, out Guid id)
    {
        id = default;
        return value is not null && value.StartsWith(IdPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(value.AsSpan(IdPrefix.Length), "N", out id)
            && id != Guid.Empty && value.AsSpan(IdPrefix.Length).SequenceEqual(id.ToString("N"));
    }
}

/// <summary>
/// Owner-scoped private agent rules over <see cref="IPrivateAgentStore"/>: revisions, subagent pins and Data Protection.
/// Saves and archives run under the owner lock that queue admission also takes.
/// </summary>
internal sealed class PrivateAgentService(ITayOsUser user, IPrivateAgentStore store, IDataProtectionProvider protection,
    IOwnerChangePublisher changes, ILogger<PrivateAgentService> logger, BuiltInAgentCatalog builtIns, AgentScheduleService schedules)
{
    public Task<IReadOnlyList<(SavedPrivateAgent Agent, AgentSubagentState[] Subagents, AgentSourceSelectionNode[] SourceNodes)>>
        ListWithSubagentsAsync(CancellationToken ct) => store.ReadAsync<IReadOnlyList<(SavedPrivateAgent, AgentSubagentState[], AgentSourceSelectionNode[])>>(
            user, async (reader, token) =>
        {
            var agents = await ReadCurrentAsync(reader, token);
            var tree = await LoadTreeAsync(reader, agents, token);
            return [.. agents.Select(agent =>
            {
                var (subagents, sources) = tree.Describe(agent);
                return (agent, subagents, sources);
            })];
        }, ct);

    public async Task<SavedPrivateAgent> SaveAsync(Guid? id, int? expectedRevision, PrivateAgentConfiguration configuration,
        CancellationToken ct)
    {
        SavedPrivateAgent? saved = null;
        await store.WriteAsync(user, async (reader, token) =>
        {
            var current = 0;
            if (id is { } existing)
            {
                current = (await reader.FindActiveAsync(existing, token) ?? throw Unavailable()).CurrentRevision;
                if (current != expectedRevision)
                {
                    throw Stale();
                }
            }
            var agent = new SavedPrivateAgent(id ?? Guid.NewGuid(), current + 1, false, configuration);
            (await LoadTreeAsync(reader, [agent], token)).Resolve(agent, saving: true);
            saved = agent;
            return new SavePrivateAgentRevision(agent.Id, agent.Revision,
                Protector(agent.Id, agent.Revision).Protect(JsonSerializer.Serialize(configuration)));
        }, ct);
        changes.Publish(user.Id, ChangeTopic.AgentDefinitions);
        return saved!;
    }

    public async Task ArchiveAsync(Guid id, int expectedRevision, CancellationToken ct)
    {
        var key = SavedPrivateAgent.IdPrefix + id.ToString("N");
        HashSet<string> referencing = [];
        IReadOnlyDictionary<Guid, int> scheduleRevisions = new Dictionary<Guid, int>();
        await store.WriteAsync(user, async (reader, token) =>
        {
            var definition = await reader.FindActiveAsync(id, token) ?? throw Unavailable();
            if (definition.CurrentRevision != expectedRevision)
            {
                throw Stale();
            }
            var active = await ReadCurrentAsync(reader, token, activeOnly: true);
            var tree = await LoadTreeAsync(reader, active, token);
            referencing = active.Where(agent => tree.References(agent, key)).Select(agent => agent.Key)
                .ToHashSet(StringComparer.Ordinal);
            scheduleRevisions = await schedules.ReadRevisionsAsync(token);
            return new ArchivePrivateAgent(id);
        }, ct);
        changes.Publish(user.Id, ChangeTopic.AgentDefinitions);
        // The archive has committed, so pause its schedules even if the request is cancelled. Admission refuses any run
        // of an archived agent in the meantime.
        await schedules.PauseForArchivedAgentAsync(key, referencing, scheduleRevisions, CancellationToken.None);
    }

    public Task<AgentDefinitionSnapshot> ReadForStartAsync(Guid id, CancellationToken ct) =>
        store.ReadAsync(user, async (reader, token) =>
        {
            var active = await ReadActiveAsync(reader, id, token);
            return (await LoadTreeAsync(reader, [active], token)).Resolve(active);
        }, ct);

    // Admission already holds the owner lock, also used by saves and archives. Workers only read the queued snapshot.
    public async Task RequireCurrentAsync(AgentDefinitionSnapshot requested, TayOsDbContextBase admissionDb, CancellationToken ct)
    {
        if (requested.BuiltInTitle is not null || requested.PrivateTitle is null || !SavedPrivateAgent.TryParseId(requested.Id, out var id))
        {
            throw Unavailable();
        }
        var reader = new PrivateAgentDbReader(admissionDb);
        var active = await ReadActiveAsync(reader, id, ct);
        if (!requested.MatchesNode(active.Snapshot()))
        {
            throw Stale();
        }
        var current = (await LoadTreeAsync(reader, [active], ct)).Resolve(active);
        if (!requested.MatchesTree(current))
        {
            throw Stale();
        }
    }

    /// <summary>Checks that a saved snapshot's agent and its exact pins are still available.</summary>
    public Task RequireAvailableAsync(AgentDefinitionSnapshot requested, CancellationToken ct) =>
        store.ReadAsync(user, async (reader, token) =>
        {
            await RequireAvailableAsync(requested, reader, builtIns, token);
            return true;
        }, ct);

    // Retry reads a previously admitted, protected snapshot, so it only needs to check that its exact pins still exist.
    internal static Task RequireAvailableAsync(AgentDefinitionSnapshot requested, TayOsDbContextBase db,
        BuiltInAgentCatalog builtIns, CancellationToken ct) =>
        RequireAvailableAsync(requested, new PrivateAgentDbReader(db), builtIns, ct);

    private static async Task RequireAvailableAsync(AgentDefinitionSnapshot requested, IPrivateAgentReader reader,
        BuiltInAgentCatalog builtIns, CancellationToken ct)
    {
        if (!AgentSubagents.TryParsePrivatePin(requested.Id, requested.Revision, out var root))
        {
            throw Unavailable();
        }
        var definition = await reader.FindActiveAsync(root.Id, ct) ?? throw Unavailable();
        if (definition.CurrentRevision != root.Revision)
        {
            throw Stale();
        }

        var privatePins = new List<(string Name, (Guid Id, int Revision) Key)>();
        foreach (var child in requested.Descendants())
        {
            if (child.Definition.BuiltInTitle is not null)
            {
                builtIns.RequireAvailablePin(child);
            }
            else if (AgentSubagents.TryParsePrivatePin(child.Definition.Id, child.Definition.Revision, out var key))
            {
                privatePins.Add((child.FunctionName, key));
            }
            else
            {
                throw AgentSubagents.Unavailable(child.FunctionName, "has an invalid private revision.");
            }
        }
        if (privatePins.Count == 0)
        {
            return;
        }
        var available = (await reader.ReadRevisionsAsync([.. privatePins.Select(pin => new PrivateAgentRevisionKey(pin.Key.Id, pin.Key.Revision))
                .Distinct()], ct))
            .Where(row => !row.Archived).Select(row => (row.AgentId, row.Revision)).ToHashSet();
        foreach (var (name, key) in privatePins)
        {
            if (!available.Contains(key))
            {
                throw AgentSubagents.Unavailable(name, "is archived or its pinned private revision is unavailable.");
            }
        }
    }

    private async Task<PrivateAgentTree> LoadTreeAsync(IPrivateAgentReader reader, IReadOnlyList<SavedPrivateAgent> roots, CancellationToken ct)
    {
        var pins = new Dictionary<(Guid, int), SavedPrivateAgent>();
        var queried = new HashSet<(Guid, int)>();
        var level = roots;
        // Resolve all roots together, fetching one level of previously unseen pins per read.
        for (var depth = 0; depth < AgentSubagents.MaxDepth && level.Count > 0; depth++)
        {
            var keys = new HashSet<PrivateAgentRevisionKey>();
            foreach (var pin in level.SelectMany(agent => agent.Configuration.Subagents))
            {
                if (pin.BuiltInFingerprint is null && AgentSubagents.TryParsePrivatePin(pin.AgentId, pin.Revision, out var key)
                    && queried.Add(key))
                {
                    keys.Add(new(key.Id, key.Revision));
                }
            }
            if (keys.Count == 0)
            {
                break;
            }
            var next = new List<SavedPrivateAgent>();
            foreach (var row in await reader.ReadRevisionsAsync(keys, ct))
            {
                if (keys.Contains(new(row.AgentId, row.Revision)) && TryRead(row) is { } agent)
                {
                    pins.Add((agent.Id, agent.Revision), agent);
                    next.Add(agent);
                }
            }
            level = next;
        }
        return new(builtIns, pins);
    }

    private async Task<SavedPrivateAgent[]> ReadCurrentAsync(IPrivateAgentReader reader, CancellationToken ct, bool activeOnly = false)
    {
        var rows = await reader.ListCurrentAsync(activeOnly, ct);
        // An unreadable definition can't dispatch, and shouldn't prevent an archive.
        return activeOnly ? [.. rows.Select(TryRead).OfType<SavedPrivateAgent>()] : [.. rows.Select(Read)];
    }

    private async Task<SavedPrivateAgent> ReadActiveAsync(IPrivateAgentReader reader, Guid id, CancellationToken ct) =>
        Read(await reader.FindActiveAsync(id, ct) ?? throw Unavailable());

    private SavedPrivateAgent? TryRead(PrivateAgentRevisionRow row)
    {
        try
        {
            return Read(row);
        }
        catch (JobFailedException error) when (error.ErrorCode == "agent_definition_unreadable")
        {
            return null;
        }
    }

    private SavedPrivateAgent Read(PrivateAgentRevisionRow row)
    {
        try
        {
            var configuration = JsonSerializer.Deserialize<PrivateAgentConfiguration>(
                Protector(row.AgentId, row.Revision).Unprotect(row.ProtectedConfiguration))
                ?? throw new JsonException("Missing private agent configuration.");
            if (configuration.Subagents is null || configuration.Tools is null)
            {
                throw new JsonException("Missing private agent subagents or tools.");
            }
            return new(row.AgentId, row.Revision, row.Archived, configuration) { CurrentRevision = row.CurrentRevision };
        }
        catch (Exception error) when (error is JsonException or CryptographicException)
        {
            logger.LogWarning("Could not read private agent {DefinitionId} revision {Revision} ({ExceptionType}).",
                row.AgentId, row.Revision, error.GetType().Name);
            throw new JobFailedException("agent_definition_unreadable", "The saved private agent configuration could not be read.");
        }
    }

    private IDataProtector Protector(Guid id, int revision) => protection.CreateProtector(
        "TaylorOS.PrivateAgentRevision.v1", user.Id.ToString("N"), id.ToString("N"),
        revision.ToString(CultureInfo.InvariantCulture));

    private static JobFailedException Unavailable() => new("agent_definition_unavailable", "This private agent is unavailable or archived.");

    internal static JobFailedException Stale() => new("agent_definition_stale",
        "This agent changed since you opened it. Refresh and review the current revision before trying again.");
}

/// <summary>Saves an owner's private agents in the <c>agents</c> schema, under the owner lock.</summary>
internal sealed class PrivateAgentDbStore : IPrivateAgentStore
{
    public async Task<T> ReadAsync<T>(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<T>> read,
        CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await read(new PrivateAgentDbReader(db), ct);
    }

    public async Task WriteAsync(ITayOsUser user, Func<IPrivateAgentReader, CancellationToken, Task<PrivateAgentChange?>> change,
        CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        switch (await change(new PrivateAgentDbReader(db), ct))
        {
            case null:
                return;
            case SavePrivateAgentRevision save:
                var definition = await db.PrivateAgentDefinitions.SingleOrDefaultAsync(row => row.Id == save.AgentId, ct);
                if (definition is null)
                {
                    db.PrivateAgentDefinitions.Add(definition = new() { Id = save.AgentId, OwnerId = db.RequiredOwnerId });
                }
                definition.CurrentRevision = save.Revision;
                db.PrivateAgentRevisions.Add(new()
                {
                    OwnerId = definition.OwnerId,
                    DefinitionId = definition.Id,
                    Version = save.Revision,
                    ProtectedConfiguration = save.ProtectedConfiguration
                });
                break;
            case ArchivePrivateAgent archive:
                (await db.PrivateAgentDefinitions.SingleAsync(row => row.Id == archive.AgentId, ct)).Archived = true;
                break;
            default:
                throw new NotSupportedException("Unknown private agent change.");
        }
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
    }
}

/// <summary>Reads private agents on a context, which may hold the owner lock.</summary>
internal sealed class PrivateAgentDbReader(TayOsDbContextBase db) : IPrivateAgentReader
{
    public async Task<IReadOnlyList<PrivateAgentRevisionRow>> ListCurrentAsync(bool activeOnly, CancellationToken ct) =>
        await (from definition in db.PrivateAgentDefinitions.AsNoTracking()
               join revision in db.PrivateAgentRevisions.AsNoTracking()
                   on new { definition.OwnerId, DefinitionId = definition.Id, Version = definition.CurrentRevision }
                   equals new { revision.OwnerId, revision.DefinitionId, revision.Version }
               where !activeOnly || !definition.Archived
               orderby definition.Archived, definition.Id
               select new PrivateAgentRevisionRow(definition.Id, revision.Version, definition.CurrentRevision,
                   definition.Archived, revision.ProtectedConfiguration)).ToListAsync(ct);

    public async Task<PrivateAgentRevisionRow?> FindActiveAsync(Guid agentId, CancellationToken ct) =>
        await (from definition in db.PrivateAgentDefinitions.AsNoTracking()
               join revision in db.PrivateAgentRevisions.AsNoTracking()
                   on new { definition.OwnerId, DefinitionId = definition.Id, Version = definition.CurrentRevision }
                   equals new { revision.OwnerId, revision.DefinitionId, revision.Version }
               where definition.Id == agentId && !definition.Archived
               select new PrivateAgentRevisionRow(definition.Id, revision.Version, definition.CurrentRevision,
                   definition.Archived, revision.ProtectedConfiguration)).SingleOrDefaultAsync(ct);

    public async Task<IReadOnlyList<PrivateAgentRevisionRow>> ReadRevisionsAsync(IReadOnlyCollection<PrivateAgentRevisionKey> keys,
        CancellationToken ct)
    {
        var ids = keys.Select(key => key.AgentId).Distinct().ToArray();
        var versions = keys.Select(key => key.Revision).Distinct().ToArray();
        var rows = await (from definition in db.PrivateAgentDefinitions.AsNoTracking()
                          join revision in db.PrivateAgentRevisions.AsNoTracking()
                              on new { definition.OwnerId, DefinitionId = definition.Id }
                              equals new { revision.OwnerId, revision.DefinitionId }
                          where ids.Contains(definition.Id) && versions.Contains(revision.Version)
                          select new PrivateAgentRevisionRow(definition.Id, revision.Version, definition.CurrentRevision,
                              definition.Archived, revision.ProtectedConfiguration)).ToListAsync(ct);
        var wanted = keys.ToHashSet();
        return [.. rows.Where(row => wanted.Contains(new(row.AgentId, row.Revision)))];
    }
}

/// <summary>Saves the built-in agents an owner hid, in the <c>agents</c> schema.</summary>
internal sealed class HiddenBuiltInAgentDbStore : IHiddenBuiltInAgentStore
{
    public async Task<IReadOnlySet<string>> ListAsync(ITayOsUser user, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await db.Set<HiddenBuiltInAgent>().Select(row => row.AgentId).ToHashSetAsync(StringComparer.Ordinal, ct);
    }

    public async Task<bool> SetHiddenAsync(ITayOsUser user, string agentId, bool hidden, CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var rows = locked.Db.Set<HiddenBuiltInAgent>();
        var existing = await rows.SingleOrDefaultAsync(row => row.AgentId == agentId, ct);
        if (hidden == (existing is not null))
        {
            return false;
        }
        if (existing is null)
        {
            rows.Add(new() { OwnerId = locked.Db.RequiredOwnerId, AgentId = agentId });
        }
        else
        {
            rows.Remove(existing);
        }
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        return true;
    }
}
