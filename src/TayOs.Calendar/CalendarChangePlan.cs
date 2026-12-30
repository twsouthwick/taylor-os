using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed record CalendarChangePlan(Guid Owner, Guid PreviewId, DateTimeOffset Expires,
    CalendarChangeRequest Request, CalendarConnection Destination, CalendarConnection? Source,
    CalendarChangeSet Changes)
{
    /// <summary>The connections the preview read, which must be unchanged when it is saved and applied.</summary>
    [JsonIgnore]
    public CalendarConnection[] Connections => Source is null ? [Destination] : [Destination, Source];

    public JobResult InitialApplyResult() => new(Changes.Actions.Select(action =>
        new TabSummary(action.Key, action.Title, "Untouched", $"{action.Label}: {action.Details}", "Calendar")).ToArray(), [], 0, 0);
}

internal sealed class CalendarChangePlans(ICalendarStore store,
    IDataProtectionProvider protection, ILogger<CalendarChangePlans> logger)
{
    internal async Task SaveAsync(CalendarChangePlan plan, JobLease lease, CancellationToken ct)
    {
        var sealedPlan = Protector(protection, plan.Owner, plan.PreviewId).Protect(JsonSerializer.SerializeToUtf8Bytes(plan));
        switch (await store.SavePlanAsync(new(plan.Owner, plan.PreviewId, plan.Destination.Alias, plan.Expires, sealedPlan),
            plan.Connections, CalendarChangeSafety.Fence(lease), ct))
        {
            case CalendarWriteResult.Saved:
                return;
            case CalendarWriteResult.LeaseLost:
                throw new OperationCanceledException("The calendar preview was cancelled or its lease was lost.", ct);
            default:
                throw CalendarChangeSafety.Stale();
        }
    }

    internal async Task<CalendarChangePlan?> ReadCompletedAsync(Guid id, CancellationToken ct) =>
        Unseal(await store.ReadCompletedPlanAsync(id, ct), id, protection, logger);

    internal static async Task<CalendarChangePlan?> ReadCompletedAsync(TayOsDbContextBase db, Guid id, IJobStateStore jobs,
        IDataProtectionProvider protection, ILogger<CalendarChangePlans> logger, CancellationToken ct) =>
        Unseal(await CalendarStore.ReadCompletedPlanAsync(db, id, jobs, ct), id, protection, logger);

    private static CalendarChangePlan? Unseal(CalendarSealedPlan? row, Guid id, IDataProtectionProvider protection,
        ILogger<CalendarChangePlans> logger)
    {
        if (row is null || row.PreviewId != id)
        {
            return null;
        }
        try
        {
            var plan = JsonSerializer.Deserialize<CalendarChangePlan>(
                Protector(protection, row.OwnerId, id).Unprotect(row.ProtectedPlan));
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

    private static IDataProtector Protector(IDataProtectionProvider protection, Guid owner, Guid id) =>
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
