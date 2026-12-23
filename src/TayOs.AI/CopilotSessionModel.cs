using Microsoft.Extensions.Options;

namespace TayOs.Ai;

/// <summary>
/// The Copilot session journal's tables, in the <c>ai</c> schema. Sessions are removed with their owner, and with their
/// job through a foreign key to <c>jobs.jobs</c> that the migration adds, so the model depends on the jobs plugin.
/// </summary>
internal sealed class CopilotSessionModel : IDbModelBuilderPlugin
{
    internal const string SchemaName = "ai";

    public string Name => "ai";
    public string Schema => SchemaName;
    public IReadOnlyCollection<string> DependsOn => ["jobs"];

    public void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfiguration(new CopilotSessionConfiguration());
        modelBuilder.ApplyConfiguration(new CopilotSessionEventConfiguration());
        var owners = PlatformTables.ReferenceEntityName(modelBuilder, PlatformTables.Owners);
        modelBuilder.Entity<CopilotSession>().HasOne(owners, null).WithMany()
            .HasForeignKey(nameof(CopilotSession.OwnerId)).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class CopilotSessionModelDesignFactory : PluginMigrationsDesignFactory<CopilotSessionModel>
{
    protected override void ConfigureProvider(DbContextOptionsBuilder options) =>
        options.UseNpgsql("Host=127.0.0.1;Database=taylordb");
}

internal static class CopilotSessionModelRegistration
{
    extension(TayOsDbContextBase db)
    {
        internal DbSet<CopilotSession> CopilotSessions => db.Set<CopilotSession>();
        internal DbSet<CopilotSessionEvent> CopilotSessionEvents => db.Set<CopilotSessionEvent>();
    }
}

/// <summary>
/// Ends and removes Copilot sessions with the jobs and connections they belong to: a finished attempt ends its running
/// sessions from the job's final status, removing a connection deletes sessions that may hold its mail, and retention
/// reconciles and deletes the rest.
/// </summary>
internal sealed class CopilotSessionLifecycle(IJobStateStore jobs) : IJobAttemptObserver, IAccountRemovalObserver
{
    public Task OnAttemptFinishedAsync(TayOsDbContextBase db, Guid ownerId, Guid jobId, int attempt, WorkItemStatus status,
        CancellationToken ct)
    {
        var ended = status switch
        {
            WorkItemStatus.Completed => CopilotSessionStatus.Completed,
            WorkItemStatus.Cancelled => CopilotSessionStatus.Cancelled,
            _ => CopilotSessionStatus.Failed
        };
        // Database time, like the job's own finish, so session and job timestamps agree.
        return db.Database.ExecuteSqlAsync($"""
            UPDATE ai.copilot_sessions SET "Status" = {ended.ToString()}, "EndedAtUtc" = clock_timestamp()
            WHERE "OwnerId" = {ownerId} AND "JobId" = {jobId} AND "Attempt" = {attempt} AND "Status" = 'Running'
            """, ct);
    }

    /// <summary>
    /// Deletes the owner's sessions of jobs that aren't tied to one connection, such as digests that read every mailbox.
    /// The connection's own jobs and their sessions go with it; cross-connection sessions may hold its mail too.
    /// </summary>
    public Task OnRemovingAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        db.CopilotSessions.Where(s => jobs.Query(db).Any(j => j.Id == s.JobId && j.ConnectionAlias == null))
            .ExecuteDeleteAsync(ct);
}

/// <summary>Ends sessions whose job attempt stopped running, then deletes expired sessions and their events.</summary>
internal sealed class CopilotSessionRetention(ISystemDbContextFactory contexts, IJobStateStore jobStates,
    IOptions<CopilotSessionOptions> options) : IRetentionPolicy
{
    public async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var jobs = jobStates.Query(db);
        var stale = db.CopilotSessions.IgnoreQueryFilters().Where(s => s.Status == CopilotSessionStatus.Running
            && !jobs.Any(j => j.Id == s.JobId && j.Status == WorkItemStatus.Running && j.Attempts == s.Attempt));
        await stale.Where(s => jobs.Any(j => j.Id == s.JobId && j.Status == WorkItemStatus.Cancelled))
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, CopilotSessionStatus.Cancelled)
                .SetProperty(s => s.EndedAtUtc, now), ct);
        await stale.ExecuteUpdateAsync(setters => setters.SetProperty(s => s.Status, CopilotSessionStatus.Failed)
            .SetProperty(s => s.EndedAtUtc, now), ct);

        var cutoff = now - options.Value.Retention;
        await db.CopilotSessions.IgnoreQueryFilters()
            .Where(s => s.Status != CopilotSessionStatus.Running && s.EndedAtUtc <= cutoff).ExecuteDeleteAsync(ct);
    }
}
