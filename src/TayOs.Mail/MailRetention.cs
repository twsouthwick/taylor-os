namespace TayOs.Mail;

/// <summary>Deletes expired prepared mailbox operations, and cleanup plans as old as the platform's job history.</summary>
internal sealed class MailRetention(ISystemDbContextFactory contexts) : IRetentionPolicy
{
    private static readonly TimeSpan PlanLifetime = TimeSpan.FromDays(30);

    public async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var planCutoff = now - PlanLifetime;
        await db.PreparedMailboxOperations.IgnoreQueryFilters().Where(o => o.ExpiresAtUtc <= now).ExecuteDeleteAsync(ct);
        await db.CleanupPlans.IgnoreQueryFilters().Where(p => p.CreatedAtUtc <= planCutoff).ExecuteDeleteAsync(ct);
    }
}

internal static class MailRetentionRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailRetention() => builder.AddRetentionPolicy<MailRetention>();
    }
}
