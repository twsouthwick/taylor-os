namespace TayOs.Mail;

/// <summary>Invalidates unstarted operations bound to a replaced grant, even if the new grant still allows moves.</summary>
internal sealed class MailReconnectObserver : IAccountReconnectObserver
{
    public async Task OnReconnectedAsync(TayOsDbContextBase db, string alias, CancellationToken ct)
    {
        await db.CleanupPlans.Where(p => p.MailboxAlias == alias
                && (p.Status == CleanupPlanStatus.Prepared || p.Status == CleanupPlanStatus.Confirmed))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, CleanupPlanStatus.Expired), ct);
        await db.PreparedMailboxOperations.Where(o => o.MailboxAlias == alias
            && o.Status == PreparedOperationStatus.Prepared).ExecuteDeleteAsync(ct);
        await db.InboxSyncStates.Where(s => s.MailboxAlias == alias && s.Status == InboxSyncStatus.Reconnect)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, InboxSyncStatus.Failed)
                .SetProperty(x => x.LastError, "Reconnected. Waiting for the next sync."), ct);
    }
}

internal static class MailReconnectRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailReconnectObserver()
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountReconnectObserver, MailReconnectObserver>());
            return builder;
        }
    }
}
