namespace TayOs.Mail;

internal sealed class MailSettingsStore(IUserDbContextFactory contexts, IOwnerChangePublisher changes, MailPlatform platform) : IMailSettings
{
    public async Task<IReadOnlySet<string>> CleanupEnabledAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return (await db.MailSettings.AsNoTracking().Where(row => row.CleanupEnabled).Select(row => row.ConnectionAlias)
            .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
    }

    public async Task<bool> SetCleanupEnabledAsync(string alias, bool enabled, Guid? grantRevision, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // A reconnect takes the same lock, so the revision can't change before this commits.
        await db.LockUserAsync(ct);
        if (!await platform.Accounts(db).AnyAsync(account => account.Alias == alias
            && (grantRevision == null || account.Revision == grantRevision), ct))
        {
            return false;
        }
        await SetAsync(db, alias, enabled, ct);
        await transaction.CommitAsync(ct);
        changes.Publish(db.RequiredOwnerId, ChangeTopic.Account(alias));
        return true;
    }

    internal static async Task SetAsync(TayOsDbContextBase db, string alias, bool enabled, CancellationToken ct)
    {
        var row = await db.MailSettings.SingleOrDefaultAsync(row => row.ConnectionAlias == alias, ct);
        if (row is null)
        {
            db.MailSettings.Add(row = new MailSettingsRow { OwnerId = db.RequiredOwnerId, ConnectionAlias = alias });
        }
        row.CleanupEnabled = enabled;
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>Allows <see cref="IMailMoveFeature"/> only for accounts whose owner enabled cleanup.</summary>
internal sealed class MailCleanupPolicy(IUserDbContextFactory contexts) : IAccountFeaturePolicy
{
    public async ValueTask<bool> AllowsAsync(AccountGrant grant, Type feature, CancellationToken ct)
    {
        if (feature != typeof(IMailMoveFeature))
        {
            return true;
        }
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.MailSettings.AnyAsync(row => row.ConnectionAlias == grant.ConnectionId && row.CleanupEnabled, ct);
    }
}

/// <summary>
/// Drops mail state tied to a replaced grant. Cleanup turns off until the owner enables it again; unconfirmed previews,
/// confirmed cleanup that hasn't started and prepared mailbox operations can't be reused; scheduled Inbox sync resumes.
/// </summary>
internal sealed class MailReconnectObserver : IAccountReconnectObserver
{
    public async Task OnReconnectedAsync(TayOsDbContextBase db, string alias, CancellationToken ct)
    {
        await db.MailSettings.Where(row => row.ConnectionAlias == alias)
            .ExecuteUpdateAsync(s => s.SetProperty(row => row.CleanupEnabled, false), ct);
        await db.CleanupPlans.Where(p => p.MailboxAlias == alias
                && (p.Status == CleanupPlanStatus.Prepared || p.Status == CleanupPlanStatus.Confirmed))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, CleanupPlanStatus.Expired), ct);
        await db.PreparedMailboxOperations.Where(o => o.MailboxAlias == alias
            && o.Status == PreparedOperationStatus.Prepared).ExecuteDeleteAsync(ct);
        // The last good snapshot and cursor stay.
        await db.InboxSyncStates.Where(s => s.MailboxAlias == alias && s.Status == InboxSyncStatus.Reconnect)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, InboxSyncStatus.Failed)
                .SetProperty(x => x.LastError, "Reconnected. Waiting for the next sync."), ct);
    }
}

internal static class MailSettingsRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailSettings()
        {
            var services = builder.Builder.Services;
            services.TryAddScoped<IMailSettings, MailSettingsStore>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IAccountReconnectObserver, MailReconnectObserver>());
            builder.AddAccountFeaturePolicy<MailCleanupPolicy>();
            return builder;
        }
    }
}
