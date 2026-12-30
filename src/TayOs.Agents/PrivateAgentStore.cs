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

internal sealed class PrivateAgentStore(ITayOsUser user, IDataProtectionProvider protection,
    IOwnerChangePublisher changes, ILogger<PrivateAgentStore> logger, BuiltInAgentCatalog builtIns, AgentScheduleService schedules)
{
    public async Task<IReadOnlyList<(SavedPrivateAgent Agent, AgentSubagentState[] Subagents, AgentSourceSelectionNode[] SourceNodes)>>
        ListWithSubagentsAsync(CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var agents = await ReadCurrentAsync(db, ct);
        var tree = await LoadTreeAsync(db, agents, ct);
        return [.. agents.Select(agent =>
        {
            var (subagents, sources) = tree.Describe(agent);
            return (agent, subagents, sources);
        })];
    }

    public async Task<SavedPrivateAgent> SaveAsync(Guid? id, int? expectedRevision, PrivateAgentConfiguration configuration,
        CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var db = locked.Db;
        var definition = id is { } existing
            ? await FindActiveAsync(db, existing, ct)
            : new PrivateAgentDefinition { Id = Guid.NewGuid(), OwnerId = db.RequiredOwnerId };
        if (id is null)
        {
            db.PrivateAgentDefinitions.Add(definition);
        }
        else if (definition.CurrentRevision != expectedRevision)
        {
            throw Stale();
        }

        var version = definition.CurrentRevision + 1;
        var saved = new SavedPrivateAgent(definition.Id, version, false, configuration);
        (await LoadTreeAsync(db, [saved], ct)).Resolve(saved, saving: true);
        definition.CurrentRevision = version;
        db.PrivateAgentRevisions.Add(new()
        {
            OwnerId = definition.OwnerId,
            DefinitionId = definition.Id,
            Version = version,
            ProtectedConfiguration = Protector(definition, version).Protect(JsonSerializer.Serialize(configuration))
        });
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(definition.OwnerId, ChangeTopic.AgentDefinitions);
        return saved;
    }

    public async Task ArchiveAsync(Guid id, int expectedRevision, CancellationToken ct)
    {
        await using var locked = await user.Data.CreateOwnerLockedAsync(ct);
        var definition = await FindActiveAsync(locked.Db, id, ct);
        if (definition.CurrentRevision != expectedRevision)
        {
            throw Stale();
        }
        var key = SavedPrivateAgent.IdPrefix + id.ToString("N");
        var active = await ReadCurrentAsync(locked.Db, ct, activeOnly: true);
        var tree = await LoadTreeAsync(locked.Db, active, ct);
        var referencing = active.Where(agent => tree.References(agent, key)).Select(agent => agent.Key)
            .ToHashSet(StringComparer.Ordinal);
        definition.Archived = true;
        var paused = await schedules.DisableForAgentAsync(locked.Db, key, referencing, ct);
        await locked.Db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        changes.Publish(definition.OwnerId, ChangeTopic.AgentDefinitions);
        if (paused)
        {
            changes.Publish(definition.OwnerId, ChangeTopic.AgentSchedules);
        }
    }

    public async Task<AgentDefinitionSnapshot> ReadForStartAsync(Guid id, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var active = await ReadActiveAsync(db, id, ct);
        return (await LoadTreeAsync(db, [active], ct)).Resolve(active);
    }

    // Admission already holds the owner lock, also used by saves and archives. Workers only read the queued snapshot.
    public async Task RequireCurrentAsync(AgentDefinitionSnapshot requested, TayOsDbContextBase admissionDb, CancellationToken ct)
    {
        if (requested.BuiltInTitle is not null || requested.PrivateTitle is null || !SavedPrivateAgent.TryParseId(requested.Id, out var id))
        {
            throw Unavailable();
        }
        var active = await ReadActiveAsync(admissionDb, id, ct);
        if (!requested.MatchesNode(active.Snapshot()))
        {
            throw Stale();
        }
        var current = (await LoadTreeAsync(admissionDb, [active], ct)).Resolve(active);
        if (!requested.MatchesTree(current))
        {
            throw Stale();
        }
    }

    /// <summary>Checks that a saved snapshot's agent and its exact pins are still available.</summary>
    public async Task RequireAvailableAsync(AgentDefinitionSnapshot requested, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await RequireAvailableAsync(requested, db, builtIns, ct);
    }

    // Retry reads a previously admitted, protected snapshot, so it only needs to check that its exact pins still exist.
    internal static async Task RequireAvailableAsync(AgentDefinitionSnapshot requested, TayOsDbContextBase db,
        BuiltInAgentCatalog builtIns, CancellationToken ct)
    {
        if (!AgentSubagents.TryParsePrivatePin(requested.Id, requested.Revision, out var root))
        {
            throw Unavailable();
        }
        var definition = await FindActiveAsync(db, root.Id, ct);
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
        var ids = privatePins.Select(pin => pin.Key.Id).Distinct().ToArray();
        var versions = privatePins.Select(pin => pin.Key.Revision).Distinct().ToArray();
        var available = (await (from agent in db.PrivateAgentDefinitions.AsNoTracking()
                                join revision in db.PrivateAgentRevisions.AsNoTracking()
                                    on new { agent.OwnerId, DefinitionId = agent.Id }
                                    equals new { revision.OwnerId, revision.DefinitionId }
                                where !agent.Archived && ids.Contains(agent.Id) && versions.Contains(revision.Version)
                                select new { agent.Id, revision.Version }).ToListAsync(ct))
            .Select(row => (row.Id, row.Version)).ToHashSet();
        foreach (var (name, key) in privatePins)
        {
            if (!available.Contains(key))
            {
                throw AgentSubagents.Unavailable(name, "is archived or its pinned private revision is unavailable.");
            }
        }
    }

    private async Task<PrivateAgentTree> LoadTreeAsync(TayOsDbContextBase db, IReadOnlyList<SavedPrivateAgent> roots, CancellationToken ct)
    {
        var pins = new Dictionary<(Guid, int), SavedPrivateAgent>();
        var queried = new HashSet<(Guid, int)>();
        var level = roots;
        // Resolve all roots together, fetching one level of previously unseen pins per query.
        for (var depth = 0; depth < AgentSubagents.MaxDepth && level.Count > 0; depth++)
        {
            var keys = new HashSet<(Guid Id, int Revision)>();
            foreach (var pin in level.SelectMany(agent => agent.Configuration.Subagents))
            {
                if (pin.BuiltInFingerprint is null && AgentSubagents.TryParsePrivatePin(pin.AgentId, pin.Revision, out var key)
                    && queried.Add(key))
                {
                    keys.Add(key);
                }
            }
            if (keys.Count == 0)
            {
                break;
            }
            var ids = keys.Select(key => key.Id).Distinct().ToArray();
            var versions = keys.Select(key => key.Revision).Distinct().ToArray();
            var rows = await (from definition in db.PrivateAgentDefinitions.AsNoTracking()
                              join revision in db.PrivateAgentRevisions.AsNoTracking()
                                  on new { definition.OwnerId, DefinitionId = definition.Id }
                                  equals new { revision.OwnerId, revision.DefinitionId }
                              where ids.Contains(definition.Id) && versions.Contains(revision.Version)
                              select new { definition, revision }).ToListAsync(ct);
            var next = new List<SavedPrivateAgent>();
            foreach (var row in rows)
            {
                if (!keys.Contains((row.definition.Id, row.revision.Version)))
                {
                    continue;
                }
                if (TryRead(row.definition, row.revision) is { } agent)
                {
                    pins.Add((agent.Id, agent.Revision), agent);
                    next.Add(agent);
                }
            }
            level = next;
        }
        return new(builtIns, pins);
    }

    private async Task<SavedPrivateAgent[]> ReadCurrentAsync(TayOsDbContextBase db, CancellationToken ct, bool activeOnly = false)
    {
        var rows = await (from definition in db.PrivateAgentDefinitions.AsNoTracking()
                          join revision in db.PrivateAgentRevisions.AsNoTracking()
                              on new { definition.OwnerId, DefinitionId = definition.Id, Version = definition.CurrentRevision }
                              equals new { revision.OwnerId, revision.DefinitionId, revision.Version }
                          where !activeOnly || !definition.Archived
                          orderby definition.Archived, definition.Id
                          select new { definition, revision }).ToListAsync(ct);
        // An unreadable definition can't dispatch, and shouldn't prevent an archive.
        return activeOnly
            ? [.. rows.Select(row => TryRead(row.definition, row.revision)).OfType<SavedPrivateAgent>()]
            : [.. rows.Select(row => Read(row.definition, row.revision))];
    }

    private async Task<SavedPrivateAgent> ReadActiveAsync(TayOsDbContextBase db, Guid id, CancellationToken ct)
    {
        var definition = await FindActiveAsync(db, id, ct);
        var row = await db.PrivateAgentRevisions.AsNoTracking().SingleAsync(
            revision => revision.DefinitionId == id && revision.Version == definition.CurrentRevision, ct);
        return Read(definition, row);
    }

    private static async Task<PrivateAgentDefinition> FindActiveAsync(TayOsDbContextBase db, Guid id, CancellationToken ct) =>
        await db.PrivateAgentDefinitions.SingleOrDefaultAsync(definition => definition.Id == id && !definition.Archived, ct)
        ?? throw Unavailable();

    private SavedPrivateAgent? TryRead(PrivateAgentDefinition definition, PrivateAgentRevision revision)
    {
        try
        {
            return Read(definition, revision);
        }
        catch (JobFailedException error) when (error.ErrorCode == "agent_definition_unreadable")
        {
            return null;
        }
    }

    private SavedPrivateAgent Read(PrivateAgentDefinition definition, PrivateAgentRevision revision)
    {
        try
        {
            var configuration = JsonSerializer.Deserialize<PrivateAgentConfiguration>(
                Protector(definition, revision.Version).Unprotect(revision.ProtectedConfiguration))
                ?? throw new JsonException("Missing private agent configuration.");
            if (configuration.Subagents is null || configuration.Tools is null)
            {
                throw new JsonException("Missing private agent subagents or tools.");
            }
            return new(definition.Id, revision.Version, definition.Archived, configuration) { CurrentRevision = definition.CurrentRevision };
        }
        catch (Exception error) when (error is JsonException or CryptographicException)
        {
            logger.LogWarning("Could not read private agent {DefinitionId} revision {Revision} ({ExceptionType}).",
                definition.Id, revision.Version, error.GetType().Name);
            throw new JobFailedException("agent_definition_unreadable", "The saved private agent configuration could not be read.");
        }
    }

    private IDataProtector Protector(PrivateAgentDefinition definition, int revision) => protection.CreateProtector(
        "TaylorOS.PrivateAgentRevision.v1", definition.OwnerId.ToString("N"), definition.Id.ToString("N"),
        revision.ToString(CultureInfo.InvariantCulture));

    private static JobFailedException Unavailable() => new("agent_definition_unavailable", "This private agent is unavailable or archived.");

    internal static JobFailedException Stale() => new("agent_definition_stale",
        "This agent changed since you opened it. Refresh and review the current revision before trying again.");
}
