using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

internal interface IJobClaimStore
{
    Task<JobSnapshot?> ClaimAsync(CancellationToken ct);
}

internal interface IJobLeaseStore
{
    Task<bool> RenewAsync(JobSnapshot job, CancellationToken ct);
    Task<bool> IsCancellationRequestedAsync(JobSnapshot job, CancellationToken ct);
    Task<bool> CheckpointAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct);
    bool PreservesWriteReceipts(JobKind kind);
    Task<bool> CheckpointWriteReceiptAsync(JobSnapshot job, int checkpoint, int progress, string message, JobResult result, CancellationToken ct);
    Task<bool> FinishAsync(JobSnapshot job, WorkItemStatus status, string message, string? error,
        JobResult? result, TimeSpan delay, CancellationToken ct, bool requireCancellation = false);
    JobResult? ReadResult(JobSnapshot job);
}

/// <summary>
/// Cross-owner job claims and scheduling reads. The worker must pick a job before it can bind an execution user.
/// Schedulers only list candidates; admission rechecks eligibility under the owner lock.
/// </summary>
internal sealed partial class JobSystemStore(ISystemDbContextFactory contexts, IOptions<JobRunnerOptions> options,
    IOwnerChangePublisher changes, JobSignals signals, ProtectedJobData cache, IEnumerable<IJobWriteReceiptPolicy>? receiptPolicies = null,
    IEnumerable<IJobCompletionObserver>? completionObservers = null, IEnumerable<IJobAttemptObserver>? attemptObservers = null)
    : IJobClaimStore, IJobLeaseStore
{
    private readonly JobRunnerOptions _options = options.Value;
    private readonly HashSet<JobKind> _receiptKinds = (receiptPolicies ?? []).Select(policy => policy.Kind).ToHashSet();

    public async Task<JobSnapshot?> ClaimAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.JobOperations.LockCapacityAsync(db, ct);
        var now = await db.JobOperations.ReadTimeAsync(db, ct);
        if (await db.Jobs.IgnoreQueryFilters().CountAsync(j => j.Status == WorkItemStatus.Running && j.LeaseUntil > now, ct)
            >= _options.MaxConcurrency)
        {
            return null;
        }

        var job = await db.JobOperations.ClaimAsync<Job>(db, now, _options.MaxAttempts, _options.LeaseDuration, ct);
        if (job is null)
        {
            return null;
        }

        await transaction.CommitAsync(ct);
        changes.Publish(job.OwnerId, ChangeTopic.Jobs);
        var snapshot = job.ToSnapshot();
        return snapshot;
    }

    public async Task<IReadOnlyList<AccountSyncDue>> ListDueAsync(JobKind kind, DateTimeOffset dueBefore, DateTimeOffset now,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        // This cross-owner read only identifies scheduling candidates; each job is queued and runs owner-scoped, and the
        // queue rechecks the connection under the owner's lock.
        var jobs = db.Jobs.IgnoreQueryFilters();
        var paused = AccountSyncStore.Paused(db, now).IgnoreQueryFilters();
        var due = await db.Set<AccountConnection>().IgnoreQueryFilters().AsNoTracking()
            .Where(a => !paused.Any(state => state.OwnerId == a.OwnerId && state.ConnectionAlias == a.Alias))
            .Where(a => !jobs.Any(j => j.OwnerId == a.OwnerId && j.ConnectionAlias == a.Alias && j.Kind == kind
                && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running || j.CreatedAt > dueBefore)))
            .Where(a => jobs.Where(j => j.OwnerId == a.OwnerId && j.ConnectionAlias == a.Alias && j.Kind == kind)
                .OrderByDescending(j => j.Sequence).Select(j => (WorkItemStatus?)j.Status).FirstOrDefault() != WorkItemStatus.Reconnect)
            .Select(a => new { a.OwnerId, a.Alias }).ToListAsync(ct);
        return due.Select(a => new AccountSyncDue(a.OwnerId, a.Alias)).ToList();
    }
}

/// <summary>Lists due accounts in a system scope, so only owner IDs and aliases cross scopes.</summary>
internal sealed class AccountSyncDueConnections(IOwnerScopeFactory scopes, TimeProvider time) : IAccountSyncDueConnections
{
    public async Task<IReadOnlyList<AccountSyncDue>> ListAsync(JobKind kind, DateTimeOffset dueBefore, CancellationToken ct)
    {
        await using var scope = await scopes.CreateSystemScopeAsync();
        return await scope.ServiceProvider.GetRequiredService<JobSystemStore>().ListDueAsync(kind, dueBefore, time.GetUtcNow(), ct);
    }
}

internal static class JobSystemStoreExtensions
{
    extension(IServiceCollection services)
    {
        internal IServiceCollection AddJobSystemStore()
        {
            services.TryAddScoped<JobSystemStore>();
            services.TryAddScoped<IJobClaimStore>(sp => sp.GetRequiredService<JobSystemStore>());
            services.TryAddScoped<IJobLeaseStore>(sp => sp.GetRequiredService<JobSystemStore>());
            services.TryAddSingleton<IAccountSyncDueConnections, AccountSyncDueConnections>();
            return services;
        }
    }
}
