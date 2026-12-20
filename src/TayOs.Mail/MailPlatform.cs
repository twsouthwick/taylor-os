namespace TayOs.Mail;

/// <summary>The platform state the mail stores compose into their own queries: jobs, connections and job leases.</summary>
internal sealed class MailPlatform(IJobStateStore jobs, IConnectedAccountState accounts)
{
    public IJobStateStore JobStore => jobs;

    /// <summary>The owner's jobs, or every owner's on a system context.</summary>
    public IQueryable<JobState> Jobs(TayOsDbContextBase db) => jobs.Query(db);

    /// <summary>The owner's connections, or every owner's on a system context.</summary>
    public IQueryable<ConnectedAccountState> Accounts(TayOsDbContextBase db) => accounts.Query(db);

    /// <summary>The owner's connections that can read mail.</summary>
    public IQueryable<ConnectedAccountState> Mailboxes(TayOsDbContextBase db) =>
        accounts.Query(db).Where(a => (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0);

    /// <summary>The owner's connections with their mail settings.</summary>
    public IQueryable<MailGrant> Grants(TayOsDbContextBase db)
    {
        var settings = db.MailSettings;
        return accounts.Query(db).Select(account => new MailGrant
        {
            Alias = account.Alias,
            Provider = account.Provider,
            Revision = account.Revision,
            CacheGeneration = account.CacheGeneration,
            Capabilities = account.Capabilities,
            CleanupEnabled = settings.Any(row => row.ConnectionAlias == account.Alias && row.CleanupEnabled)
        });
    }

    public Task<JobLeaseState> LockAsync(JobLease lease, TayOsDbContextBase db, CancellationToken ct) =>
        jobs.LockLeaseAsync(db, lease, ct);

    public bool TryReadResult(JobState job, out JobResult? result) => jobs.TryReadResult(job, out result);

    public Task InvalidateCacheAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        accounts.InvalidateCacheAsync(db, alias, ct);
}

internal static class MailPlatformRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailPlatform()
        {
            builder.Builder.Services.TryAddSingleton<MailPlatform>();
            return builder;
        }
    }
}
