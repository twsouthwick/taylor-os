namespace TayOs.Mail;

/// <summary>
/// Deletes expired prepared mailbox operations, cleanup plans as old as the platform's job history, and saved message bodies
/// that an account can no longer read or whose message left every synced folder.
/// </summary>
internal sealed class MailRetention(ISystemDbContextFactory contexts, IConnectedAccountState accounts) : IRetentionPolicy
{
    private static readonly TimeSpan PlanLifetime = TimeSpan.FromDays(30);

    public async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var planCutoff = now - PlanLifetime;
        await db.PreparedMailboxOperations.IgnoreQueryFilters().Where(o => o.ExpiresAtUtc <= now).ExecuteDeleteAsync(ct);
        await db.CleanupPlans.IgnoreQueryFilters().Where(p => p.CreatedAtUtc <= planCutoff).ExecuteDeleteAsync(ct);

        // Sync purges bodies as messages leave; this also covers a grant that lost mail read or was disconnected.
        var readable = accounts.Query(db).Where(a => ConnectedAccountState.HasAccess(a.AccessIds, MailAccountAccess.ReadId));
        var inbox = db.InboxMessages.IgnoreQueryFilters();
        var folders = db.MailFolderMessages.IgnoreQueryFilters();
        var sent = db.SentMailMessages.IgnoreQueryFilters();
        await db.MessageBodies.IgnoreQueryFilters().Where(b =>
                !readable.Any(a => a.OwnerId == b.OwnerId && a.Alias == b.MailboxAlias)
                || (!inbox.Any(m => m.OwnerId == b.OwnerId && m.MailboxAlias == b.MailboxAlias && m.ProviderMessageId == b.ProviderMessageId)
                    && !folders.Any(m => m.OwnerId == b.OwnerId && m.MailboxAlias == b.MailboxAlias && m.ProviderMessageId == b.ProviderMessageId)
                    && !sent.Any(m => m.OwnerId == b.OwnerId && m.MailboxAlias == b.MailboxAlias && m.ProviderMessageId == b.ProviderMessageId)))
            .ExecuteDeleteAsync(ct);
    }
}

internal static class MailRetentionRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailRetention() => builder.AddRetentionPolicy<MailRetention>();
    }
}
