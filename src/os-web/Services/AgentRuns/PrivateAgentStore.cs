using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services.AgentRuns;

internal sealed record PrivateAgentTool(string Id, bool Required, AgentRunTarget? Target);

internal sealed record PrivateAgentConfiguration(string Title, string Instructions, PrivateAgentTool[] Tools)
{
    public bool CardOutput { get; init; }
}

internal sealed record SavedPrivateAgent(Guid Id, int Revision, bool Archived, PrivateAgentConfiguration Configuration)
{
    internal const string IdPrefix = "private:";

    public AgentDefinitionSnapshot Snapshot() => new(IdPrefix + Id.ToString("N"),
        Revision.ToString(CultureInfo.InvariantCulture), Configuration.Instructions,
        [.. Configuration.Tools.Where(tool => tool.Target is not null).Select(tool => new AgentRunToolSelection(tool.Id, tool.Target!))])
    {
        PrivateTitle = Configuration.Title,
        CardOutput = Configuration.CardOutput
    };
}

internal sealed class PrivateAgentStore(IUserDbContextFactory contexts, IDataProtectionProvider protection,
    IOwnerChangePublisher changes, ILogger<PrivateAgentStore> logger)
{
    public async Task<IReadOnlyList<SavedPrivateAgent>> ListAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var rows = await (from definition in db.PrivateAgentDefinitions.AsNoTracking()
                          join revision in db.PrivateAgentRevisions.AsNoTracking()
                              on new { definition.OwnerId, DefinitionId = definition.Id, Version = definition.CurrentRevision }
                              equals new { revision.OwnerId, revision.DefinitionId, revision.Version }
                          orderby definition.Archived, definition.Id
                          select new { definition, revision }).ToListAsync(ct);
        return [.. rows.Select(row => Read(row.definition, row.revision))];
    }

    public async Task<SavedPrivateAgent> SaveAsync(Guid? id, int? expectedRevision, PrivateAgentConfiguration configuration,
        CancellationToken ct)
    {
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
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

        var version = ++definition.CurrentRevision;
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
        return new(definition.Id, version, false, configuration);
    }

    public async Task ArchiveAsync(Guid id, int expectedRevision, CancellationToken ct)
    {
        await using var locked = await contexts.CreateOwnerLockedAsync(ct);
        var definition = await FindActiveAsync(locked.Db, id, ct);
        if (definition.CurrentRevision != expectedRevision)
        {
            throw Stale();
        }
        definition.Archived = true;
        var paused = await AgentScheduleStore.DisableForAgentAsync(locked.Db, SavedPrivateAgent.IdPrefix + id.ToString("N"), ct);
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
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        return await ReadActiveSnapshotAsync(db, id, ct);
    }

    // Admission already holds the owner lock, also used by saves and archives. Workers only read the queued snapshot.
    public async Task RequireCurrentAsync(AgentDefinitionSnapshot requested, TayOsDbContextBase admissionDb, CancellationToken ct)
    {
        if (requested.BuiltInTitle is not null || requested.PrivateTitle is null || !TryParseId(requested.Id, out var id))
        {
            throw Unavailable();
        }
        var current = await ReadActiveSnapshotAsync((TayOsDbContext)admissionDb, id, ct);
        if (requested.Revision != current.Revision || requested.PrivateTitle != current.PrivateTitle
            || requested.Instructions != current.Instructions || requested.CardOutput != current.CardOutput
            || !requested.Tools.SequenceEqual(current.Tools))
        {
            throw Stale();
        }
    }

    public static Task<bool> IsActiveAsync(TayOsDbContext db, string snapshotId, CancellationToken ct) =>
        TryParseId(snapshotId, out var id)
            ? db.PrivateAgentDefinitions.AnyAsync(definition => definition.Id == id && !definition.Archived, ct)
            : Task.FromResult(false);

    private static bool TryParseId(string value, out Guid id)
    {
        id = default;
        return value.StartsWith(SavedPrivateAgent.IdPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(value.AsSpan(SavedPrivateAgent.IdPrefix.Length), "N", out id);
    }

    private async Task<AgentDefinitionSnapshot> ReadActiveSnapshotAsync(TayOsDbContext db, Guid id, CancellationToken ct)
    {
        var definition = await FindActiveAsync(db, id, ct);
        var row = await db.PrivateAgentRevisions.AsNoTracking().SingleAsync(
            revision => revision.DefinitionId == id && revision.Version == definition.CurrentRevision, ct);
        return Read(definition, row).Snapshot();
    }

    private static async Task<PrivateAgentDefinition> FindActiveAsync(TayOsDbContext db, Guid id, CancellationToken ct) =>
        await db.PrivateAgentDefinitions.SingleOrDefaultAsync(definition => definition.Id == id && !definition.Archived, ct)
        ?? throw Unavailable();

    private SavedPrivateAgent Read(PrivateAgentDefinition definition, PrivateAgentRevision revision)
    {
        try
        {
            var configuration = JsonSerializer.Deserialize<PrivateAgentConfiguration>(
                Protector(definition, revision.Version).Unprotect(revision.ProtectedConfiguration))
                ?? throw new JsonException("Missing private agent configuration.");
            return new(definition.Id, revision.Version, definition.Archived, configuration);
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

internal static class PrivateAgentStoreRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddPrivateAgentStore()
        {
            builder.Builder.Services.TryAddScoped<PrivateAgentStore>();
            return builder;
        }
    }
}
