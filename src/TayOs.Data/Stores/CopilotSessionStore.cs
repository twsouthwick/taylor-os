using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

public sealed class CopilotSessionOptions
{
    /// <summary>
    /// How long a finished Copilot session and its events are kept. Sessions are also deleted with their job, so job
    /// history retention (30 days) is the effective upper bound.
    /// </summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(30);
}

internal sealed record CopilotSessionView(Guid Id, Guid JobId, int Attempt, string Agent, string? Model,
    CopilotSessionStatus Status, DateTimeOffset StartedAtUtc, DateTimeOffset? EndedAtUtc);

/// <param name="Payload">The redacted payload, or null when it can no longer be decrypted.</param>
internal sealed record CopilotSessionEventView(long Sequence, CopilotSessionEventType Type, DateTimeOffset TimestampUtc,
    JsonObject? Payload);

/// <summary>
/// Copilot session journals (#263) for the current user. Background jobs run in their job owner's scope, never a request's.
/// Payloads are validated, redacted and protected before they're saved, and are never logged. Sessions end with their job
/// attempt in <see cref="PostgresJobQueue.FinishAsync"/>, from the job's final status.
/// </summary>
internal interface ICopilotSessionStore
{
    /// <summary>Starts a running session for one attempt of the owner's job.</summary>
    Task<Guid> StartAsync(Guid jobId, int attempt, string agent, string? model, CancellationToken ct);

    /// <summary>
    /// Appends event <paramref name="sequence"/> to a running session. Returns false when the session isn't the owner's or
    /// has already ended. Throws <see cref="ArgumentException"/>, before anything is saved, for a payload that doesn't
    /// match its event type.
    /// </summary>
    Task<bool> AppendAsync(Guid sessionId, long sequence, CopilotSessionEventType type, JsonObject payload,
        CancellationToken ct);

    /// <summary>The owner's running sessions, then the most recently started, up to <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<CopilotSessionView>> ListAsync(int limit, CancellationToken ct);

    Task<CopilotSessionView?> GetAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Reads the session's events in sequence order, after <paramref name="afterSequence"/>.</summary>
    Task<IReadOnlyList<CopilotSessionEventView>> ReadEventsAsync(Guid sessionId, long afterSequence, int limit,
        CancellationToken ct);
}

internal sealed class CopilotSessionStore(IUserDbContextFactory contexts, ICurrentUser currentUser, ProtectedCache protection,
    TimeProvider time, IJobStateStore jobs)
    : ICopilotSessionStore
{
    internal const int MaxNameLength = 128;
    internal const int MaxPage = 500;

    public async Task<Guid> StartAsync(Guid jobId, int attempt, string agent, string? model, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        if (!await jobs.Query(db).AnyAsync(j => j.Id == jobId, ct))
        {
            throw new InvalidOperationException("The job isn't the owner's.");
        }

        var session = new CopilotSession
        {
            Id = Guid.NewGuid(), JobId = jobId, Attempt = attempt,
            Agent = Name(agent) ?? "agent", Model = Name(model),
            Status = CopilotSessionStatus.Running, StartedAtUtc = time.GetUtcNow()
        };
        db.CopilotSessions.Add(session);
        await db.SaveChangesAsync(ct);
        return session.Id;
    }

    public async Task<bool> AppendAsync(Guid sessionId, long sequence, CopilotSessionEventType type,
        JsonObject payload, CancellationToken ct)
    {
        var ownerId = currentUser.User.Id;
        ArgumentOutOfRangeException.ThrowIfLessThan(sequence, 1);
        var json = CopilotSessionPayloads.Sanitize(type, payload).ToJsonString();
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The row lock serializes the append with the job finishing or retention ending the session.
        var running = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM copilot_sessions
            WHERE "Id" = {sessionId} AND "OwnerId" = {ownerId} AND "Status" = 'Running'
            FOR UPDATE
            """).ToListAsync(ct);
        if (running.Count == 0)
        {
            return false;
        }

        db.CopilotSessionEvents.Add(new CopilotSessionEvent
        {
            SessionId = sessionId, Sequence = sequence, Type = type, TimestampUtc = time.GetUtcNow(),
            Payload = protection.ForCopilotSession(ownerId, sessionId).Protect(json)
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<CopilotSessionView>> ListAsync(int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        // Running sessions come first so the limit never hides one behind newer finished sessions.
        return await Views(db.CopilotSessions.AsNoTracking().OrderByDescending(s => s.Status == CopilotSessionStatus.Running)
                .ThenByDescending(s => s.StartedAtUtc).ThenBy(s => s.Id))
            .Take(Math.Clamp(limit, 0, MaxPage)).ToListAsync(ct);
    }

    public async Task<CopilotSessionView?> GetAsync(Guid sessionId, CancellationToken ct)
    {
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        return await Views(db.CopilotSessions.AsNoTracking().Where(s => s.Id == sessionId)).SingleOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<CopilotSessionEventView>> ReadEventsAsync(Guid sessionId, long afterSequence,
        int limit, CancellationToken ct)
    {
        var ownerId = currentUser.User.Id;
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var rows = await db.CopilotSessionEvents.AsNoTracking()
            .Where(e => e.SessionId == sessionId && e.Sequence > afterSequence)
            .OrderBy(e => e.Sequence).Take(Math.Clamp(limit, 0, MaxPage)).ToListAsync(ct);
        var protector = protection.ForCopilotSession(ownerId, sessionId);
        return [.. rows.Select(e => new CopilotSessionEventView(e.Sequence, e.Type, e.TimestampUtc,
            ProtectedCache.TryUnprotect(protector, e.Payload, out var json) && json is not null ? Parse(json) : null))];
    }

    private static IQueryable<CopilotSessionView> Views(IQueryable<CopilotSession> sessions) =>
        sessions.Select(s => new CopilotSessionView(s.Id, s.JobId, s.Attempt, s.Agent, s.Model, s.Status, s.StartedAtUtc,
            s.EndedAtUtc));

    private static JsonObject? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Name(string? value)
    {
        var clean = value is null ? null : new string([.. value.Where(c => !char.IsControl(c)).Take(MaxNameLength)]).Trim();
        return string.IsNullOrEmpty(clean) ? null : clean;
    }

    /// <summary>
    /// Deletes the owner's sessions of jobs that aren't tied to one connection, such as digests that read every mailbox.
    /// Called when a connection is removed, because their prompts may hold that mailbox's mail.
    /// </summary>
    internal static Task<int> DeleteCrossConnectionAsync(TayOsDbContext db, IJobStateStore jobs, CancellationToken ct) =>
        db.CopilotSessions.Where(s => jobs.Query(db).Any(j => j.Id == s.JobId && j.ConnectionAlias == null)).ExecuteDeleteAsync(ct);
}
