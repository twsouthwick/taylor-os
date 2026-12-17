using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed class JobRunnerOptions
{
    public int MaxConcurrency { get; set; } = 1;
    public int MaxAttempts { get; set; } = 3;
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);
}

internal sealed class PostgresJobQueue(
    IDbContextFactory<TayOsDbContext> contexts,
    OwnerScopedDbContextFactory ownerContexts,
    IOptions<JobRunnerOptions> options,
    JobSignals signals)
{
    private readonly JobRunnerOptions _options = options.Value;

    public async Task<Job> EnqueueAsync(Guid ownerId, TabWorkRequest request, bool replaySafe, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Assign queue sequence numbers in commit order for each owner.
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);

        var alias = request.ConnectionAlias;
        var key = $"request:{request.Id}";
        if (request.Kind == JobKind.ApplyCleanupPlan)
        {
            var preview = await db.Jobs.SingleOrDefaultAsync(j => j.Id == request.PreviewJobId
                && j.Kind == JobKind.BuildCleanupPreview && j.Status == WorkItemStatus.Completed, ct)
                ?? throw new InvalidOperationException("Confirm a completed cleanup preview before queueing cleanup.");
            alias = preview.ConnectionAlias;
            key = $"confirm:{preview.Id:N}";
        }

        if (alias is null && request.Kind != JobKind.AnalyzeDashboard)
        {
            throw new InvalidOperationException("Select a connection before queueing this job.");
        }

        if (alias is not null && !await db.MailboxAccounts.AnyAsync(a => a.Alias == alias, ct))
        {
            throw new InvalidOperationException("The selected connection does not belong to this owner.");
        }

        if (request.Kind == JobKind.SyncCalendar && !await db.ConnectedAccounts.AnyAsync(
            a => a.ConnectionId == alias && a.Provider == ConnectedAccountSettings.Graph, ct))
        {
            throw new InvalidOperationException("Select an owned Outlook account to refresh its calendars.");
        }

        var existing = await db.Jobs.SingleOrDefaultAsync(j => j.IdempotencyKey == key, ct);
        if (existing is not null)
        {
            if (existing.Kind != request.Kind || existing.ConnectionAlias != alias)
            {
                throw new InvalidOperationException("The request ID already belongs to a different job.");
            }

            return existing;
        }

        var job = NewJob(ownerId, request.Kind, alias, key, replaySafe,
            JsonSerializer.Serialize(new DashboardJobPayload(request.Source, request.Title, request.Description)),
            await DatabaseTimeAsync(db, ct));
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        signals.Publish(ownerId, wakeWorker: true);
        return job;
    }

    internal static async Task<bool> LockActiveLeaseAsync(TayOsDbContext db, Job job, CancellationToken ct) =>
        (await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM jobs
            WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
              AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp() AND NOT "CancelRequested"
            FOR UPDATE
            """).ToListAsync(ct)).Count == 1;

    public async Task<Job?> RetryAsync(Guid ownerId, Guid id, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);

        var original = await db.Jobs.SingleOrDefaultAsync(j => j.Id == id && j.ReplaySafe
            && (j.Status == WorkItemStatus.Failed || j.Status == WorkItemStatus.Reconnect), ct);
        if (original is null)
        {
            return null;
        }

        var key = $"retry:{id:N}";
        var existing = await db.Jobs.SingleOrDefaultAsync(j => j.IdempotencyKey == key, ct);
        if (existing is not null)
        {
            return existing;
        }

        var job = NewJob(ownerId, original.Kind, original.ConnectionAlias, key, original.ReplaySafe,
            original.Payload, await DatabaseTimeAsync(db, ct));
        job.ExecutionId = original.ExecutionId;
        job.Checkpoint = original.Checkpoint;
        job.Progress = original.Progress;
        job.Result = original.Result;
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        signals.Publish(ownerId, wakeWorker: true);
        return job;
    }

    public async Task<bool> CancelAsync(Guid ownerId, Guid id, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(ownerId, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs
            SET "CancelRequested" = true, "UpdatedAt" = clock_timestamp(),
                "Status" = CASE WHEN "Status" = 'Queued' THEN 'Cancelled' ELSE "Status" END,
                "CompletedAt" = CASE WHEN "Status" = 'Queued' THEN clock_timestamp() ELSE NULL END,
                "Error" = CASE WHEN "Status" = 'Queued' THEN NULL ELSE "Error" END,
                "Message" = CASE WHEN "Status" = 'Queued' THEN 'Cancelled.' ELSE 'Cancellation requested.' END
            WHERE "OwnerId" = {ownerId} AND "Id" = {id} AND "Status" IN ('Queued', 'Running') AND NOT "CancelRequested"
            """, ct);
        if (updated != 0)
        {
            signals.Publish(ownerId, wakeWorker: true);
        }

        return updated != 0;
    }

    public async Task<Job?> ClaimAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockCapacityAsync(db, ct);
        var now = await DatabaseTimeAsync(db, ct);
        if (await db.Jobs.IgnoreQueryFilters().CountAsync(j => j.Status == WorkItemStatus.Running && j.LeaseUntil > now, ct)
            >= _options.MaxConcurrency)
        {
            return null;
        }

        // A delayed or locked lane head still blocks later work in that lane.
        var candidates = await db.Jobs.FromSql($"""
            SELECT j.* FROM jobs AS j
            WHERE ((j."Status" = 'Queued' AND j."AvailableAt" <= {now})
                   OR (j."Status" = 'Running' AND j."LeaseUntil" <= {now}))
              AND NOT EXISTS (
                  SELECT 1 FROM jobs AS earlier
                  WHERE earlier."OwnerId" = j."OwnerId" AND earlier."Lane" = j."Lane"
                    AND earlier."Sequence" < j."Sequence" AND earlier."Status" IN ('Queued', 'Running'))
            ORDER BY j."Sequence"
            LIMIT 1 FOR UPDATE OF j SKIP LOCKED
            """).IgnoreQueryFilters().ToListAsync(ct);
        if (candidates.SingleOrDefault() is not Job job)
        {
            return null;
        }

        db.SetOwner(job.OwnerId);
        job.UpdatedAt = now;
        if (job.CancelRequested || (job.Status == WorkItemStatus.Running && (!job.ReplaySafe || job.Attempts >= _options.MaxAttempts)))
        {
            job.Status = job.CancelRequested ? WorkItemStatus.Cancelled : WorkItemStatus.Failed;
            job.Message = job.CancelRequested ? "Cancelled."
                : job.ReplaySafe ? "The job lost its lease and exhausted its attempts."
                : "The outcome is unknown. Reconcile it or create a new preview before trying again.";
            job.Error = job.CancelRequested ? null : "lease_expired";
            job.CompletedAt = now;
            job.LeaseToken = null;
            job.LeaseUntil = null;
        }
        else
        {
            job.Status = WorkItemStatus.Running;
            job.Attempts++;
            job.StartedAt ??= now;
            job.LeaseUntil = now + _options.LeaseDuration;
            job.LeaseToken = Guid.NewGuid();
            job.Message = job.Attempts == 1 ? "Running." : $"Running attempt {job.Attempts}.";
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        signals.Publish(job.OwnerId);
        return job;
    }

    public async Task<bool> RenewAsync(Job job, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(job.OwnerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockCapacityAsync(db, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs SET "LeaseUntil" = clock_timestamp() + {_options.LeaseDuration}
            WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
              AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp() AND NOT "CancelRequested"
            """, ct);
        await transaction.CommitAsync(ct);
        return updated != 0;
    }

    public async Task<bool> CheckpointAsync(Job job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(job.OwnerId, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs SET "Checkpoint" = {checkpoint}, "Progress" = {progress}, "Message" = {message},
                            "Result" = CAST({JsonSerializer.Serialize(result)} AS jsonb), "UpdatedAt" = clock_timestamp()
            WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
              AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp() AND NOT "CancelRequested"
            """, ct);
        if (updated != 0)
        {
            signals.Publish(job.OwnerId);
        }

        return updated != 0;
    }

    public async Task<bool> FinishAsync(Job job, WorkItemStatus status, string message, string? error,
        JobResult? result, TimeSpan delay, CancellationToken ct, bool requireCancellation = false)
    {
        await using var db = await ownerContexts.CreateDbContextAsync(job.OwnerId, ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE jobs
            SET "Status" = CASE WHEN "CancelRequested" THEN 'Cancelled' ELSE {status.ToString()} END,
                "Message" = CASE WHEN "CancelRequested" THEN 'Cancelled.' ELSE {message} END,
                "Error" = CASE WHEN "CancelRequested" THEN NULL ELSE {error} END,
                "Result" = CASE WHEN "CancelRequested" THEN "Result"
                           ELSE COALESCE(CAST({(result is null ? null : JsonSerializer.Serialize(result))} AS jsonb), "Result") END,
                "Progress" = CASE WHEN NOT "CancelRequested" AND {status == WorkItemStatus.Completed} THEN 100 ELSE "Progress" END,
                "UpdatedAt" = clock_timestamp(), "AvailableAt" = clock_timestamp() + {delay},
                "CompletedAt" = CASE WHEN NOT "CancelRequested" AND {status == WorkItemStatus.Queued} THEN NULL ELSE clock_timestamp() END,
                "LeaseToken" = NULL, "LeaseUntil" = NULL
            WHERE "OwnerId" = {job.OwnerId} AND "Id" = {job.Id} AND "Status" = 'Running'
              AND "LeaseToken" = {job.LeaseToken} AND "LeaseUntil" > clock_timestamp()
              AND (NOT {requireCancellation} OR "CancelRequested")
            """, ct);
        if (updated != 0)
        {
            signals.Publish(job.OwnerId, wakeWorker: true);
        }

        return updated != 0;
    }

    private static Job NewJob(Guid ownerId, JobKind kind, string? alias, string key, bool replaySafe, string payload, DateTimeOffset now)
    {
        var id = Guid.NewGuid();
        return new Job
        {
            Id = id, ExecutionId = id, OwnerId = ownerId, Kind = kind, ConnectionAlias = alias, Lane = alias ?? "",
            IdempotencyKey = key, ReplaySafe = replaySafe, Payload = payload,
            CreatedAt = now, UpdatedAt = now, AvailableAt = now
        };
    }

    private static Task LockCapacityAsync(TayOsDbContext db, CancellationToken ct) =>
        // Serialize capacity checks with renewals so an uncommitted renewal cannot hide an occupied slot.
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('taylor-os:web-job-capacity', 0))", ct);

    private static async Task<DateTimeOffset> DatabaseTimeAsync(TayOsDbContext db, CancellationToken ct) =>
        (await db.Database.SqlQuery<DateTimeOffset>($"""SELECT clock_timestamp() AS "Value" """).ToListAsync(ct)).Single();
}
