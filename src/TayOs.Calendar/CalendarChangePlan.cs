using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed record CalendarConnection(string Alias, Guid Revision, long Generation);

internal sealed record CalendarChangePlan(Guid Owner, Guid PreviewId, DateTimeOffset Expires,
    CalendarChangeRequest Request, CalendarConnection Destination, CalendarConnection? Source,
    CalendarChangeSet Changes)
{
    public JobResult InitialApplyResult() => new(Changes.Actions.Select(action =>
        new TabSummary(action.Key, action.Title, "Untouched", $"{action.Label}: {action.Details}", "Calendar")).ToArray(), [], 0, 0);
}

internal sealed class CalendarChangePlans(IUserDbContextFactory contexts, CalendarStore store,
    IJobStateStore jobs, IDataProtectionProvider protection, ILogger<CalendarChangePlans> logger)
{
    internal async Task SaveAsync(CalendarChangePlan plan, JobLease lease, CancellationToken ct)
    {
        await using var db = await store.OpenLockedAsync(ct);
        if (!await jobs.HoldsLeaseAsync(db, lease, lockForCommit: true, ct))
        {
            throw new OperationCanceledException("The calendar preview was cancelled or its lease was lost.", ct);
        }
        if (!await CalendarChangeSafety.IsCurrentAsync(store, db, plan, ct))
        {
            throw CalendarChangeSafety.Stale();
        }

        var row = await db.CalendarPlans.SingleOrDefaultAsync(p => p.PreviewId == plan.PreviewId, ct);
        var sealedPlan = Protector(plan.Owner, plan.PreviewId).Protect(JsonSerializer.SerializeToUtf8Bytes(plan));
        if (row is null)
        {
            db.CalendarPlans.Add(new CalendarPlanRow { OwnerId = plan.Owner, PreviewId = plan.PreviewId,
                ConnectionAlias = plan.Destination.Alias, Expires = plan.Expires, ProtectedPlan = sealedPlan });
        }
        else
        {
            row.Expires = plan.Expires;
            row.ProtectedPlan = sealedPlan;
        }
        await db.SaveChangesAsync(ct);
        await db.Database.CommitTransactionAsync(ct);
    }

    internal async Task<CalendarChangePlan?> ReadCompletedAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await ReadCompletedAsync(db, id, ct);
    }

    internal async Task<CalendarChangePlan?> ReadCompletedAsync(TayOsDbContextBase db, Guid id, CancellationToken ct)
    {
        var row = await db.CalendarPlans.AsNoTracking().SingleOrDefaultAsync(p => p.PreviewId == id, ct);
        if (row is null || !await jobs.IsCompletedAsync(db, id, CalendarJobKinds.PreviewCalendarChanges, row.ConnectionAlias, ct))
        {
            return null;
        }
        try
        {
            var plan = JsonSerializer.Deserialize<CalendarChangePlan>(Protector(row.OwnerId, id).Unprotect(row.ProtectedPlan));
            return plan is not null && plan.Owner == row.OwnerId && plan.PreviewId == id
                && plan.Destination.Alias == row.ConnectionAlias && plan.Request.Destination.Connection == row.ConnectionAlias
                && plan.Request.Source?.Connection == plan.Source?.Alias && plan.Changes.Actions.Length > 0 ? plan : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            logger.LogWarning("The saved calendar preview was unreadable ({FailureType}).", ex.GetType().Name);
            return null;
        }
    }

    private IDataProtector Protector(Guid owner, Guid id) =>
        protection.CreateProtector("TaylorOS.Calendar.ChangePlan.v1", owner.ToString("N"), id.ToString("N"));
}

internal sealed class CalendarRetention(ISystemDbContextFactory contexts) : IRetentionPolicy
{
    public async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await db.CalendarPlans.IgnoreQueryFilters().Where(row => row.Expires <= now).ExecuteDeleteAsync(ct);
    }
}

internal static class CalendarChangePlansRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCalendarChangePlans()
        {
            builder.Builder.Services.TryAddScoped<CalendarChangePlans>();
            return builder.AddRetentionPolicy<CalendarRetention>();
        }
    }
}
