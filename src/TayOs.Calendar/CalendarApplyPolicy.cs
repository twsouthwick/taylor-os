using TayOs.Services;

namespace TayOs.Calendar;

/// <summary>The approval rules a reviewed calendar change must meet. It reads no state.</summary>
internal static class CalendarApplyPolicy
{
    /// <summary>
    /// Whether a job may apply a saved preview: the job's owner made it for the job's connection, it hasn't expired, and
    /// no earlier attempt of the job reached a write.
    /// </summary>
    internal static bool CanApply(CalendarChangePlan? plan, JobContext context, DateTimeOffset now) =>
        context.Checkpoint == 0 && plan is not null && plan.Owner == context.User.Id
        && plan.Destination.Alias == context.Job.ConnectionAlias && plan.Expires > now;

    /// <summary>Whether a reviewed change may still be sent: the attempt's owner made the preview and it hasn't expired.</summary>
    internal static bool CanWrite(CalendarChangePlan plan, JobLease lease, DateTimeOffset now) =>
        plan.Owner == lease.OwnerId && plan.Expires > now;
}
