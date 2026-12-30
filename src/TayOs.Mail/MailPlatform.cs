using System.Text.Json;

namespace TayOs.Mail;

/// <summary>The platform state the mail stores compose into their own queries: jobs, connections and job leases.</summary>
internal sealed class MailPlatform(IJobStateStore jobs, IConnectedAccountState accounts, IServiceProvider services, ILogger<MailPlatform> logger)
{
    public IJobStateStore JobStore => jobs;

    public T? AccountMetadata<T>(string provider) where T : class =>
        services.GetKeyedService<AccountProviderMetadata>(provider)?.Features.Get<T>();

    /// <summary>The owner's jobs, or every owner's on a system context.</summary>
    public IQueryable<JobState> Jobs(TayOsDbContextBase db) => jobs.Query(db);

    /// <summary>The owner's connections, or every owner's on a system context.</summary>
    public IQueryable<ConnectedAccountState> Accounts(TayOsDbContextBase db) => accounts.Query(db);

    /// <summary>The owner's connections that can read mail.</summary>
    public IQueryable<ConnectedAccountState> Mailboxes(TayOsDbContextBase db) =>
        accounts.Query(db).Where(a => (a.Access & ConnectedAccountAccess.MailRead) != 0);

    public IQueryable<ConnectedAccountState> AccountsWithoutMailRead(TayOsDbContextBase db) =>
        accounts.Query(db).Where(a => (a.Access & ConnectedAccountAccess.MailRead) == 0);

    public IQueryable<MailGrant> Grants(TayOsDbContextBase db) =>
        accounts.Query(db).Select(account => new MailGrant
        {
            Alias = account.Alias,
            Provider = account.Provider,
            Revision = account.Revision,
            CacheGeneration = account.CacheGeneration,
            Access = account.Access,
            CanMoveMail = (account.Access & ConnectedAccountAccess.MailWrite) != 0
        });

    public Task<JobLeaseState> LockAsync(JobLease lease, TayOsDbContextBase db, CancellationToken ct) =>
        jobs.LockLeaseAsync(db, lease, ct);

    public Task<JobLeaseState> LockAsync(CleanupLease lease, TayOsDbContextBase db, CancellationToken ct) =>
        LockAsync(new JobLease(lease.OwnerId, lease.JobId, lease.Token), db, ct);

    public Task<JobLeaseState> LockAsync(MailJobLease lease, TayOsDbContextBase db, CancellationToken ct) =>
        LockAsync(new JobLease(lease.OwnerId, lease.JobId, lease.Token), db, ct);

    public InboxBriefing? ReadBriefing(JobState job, out JobResult? result)
    {
        if (jobs.TryReadResult(job, out result))
        {
            try
            {
                return result?.GetInboxBriefing();
            }
            catch (JsonException)
            {
                logger.LogWarning("The saved Inbox briefing for job {JobId} could not be read.", job.Id);
            }
        }
        return null;
    }

    public Task InvalidateCacheAsync(TayOsDbContextBase db, string alias, CancellationToken ct) =>
        accounts.InvalidateCacheAsync(db, alias, ct);
}

internal static class MailPlatformRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailPlatform()
        {
            builder.Builder.Services.TryAddScoped<MailPlatform>();
            return builder;
        }
    }
}
