using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

/// <summary>
/// Per-mailbox sender keep rules: declining or keeping a group, learning kept senders' vectors, and listing, forgetting
/// or resetting what was learned. Each change also drops the kept mail from any unconfirmed preview.
/// </summary>
internal sealed partial class CleanupPlanStore
{
    /// <summary>
    /// Removes one group from an unconfirmed plan and records the decline for its senders, once per sender per preview,
    /// so two separate skips teach Taylor OS to keep a sender. The skipped mail's embeddings are learned for each sender.
    /// With <paramref name="keepSender"/>, the sender's mail in this mailbox is always left alone. Returns null when the
    /// plan can no longer be changed.
    /// </summary>
    public async Task<CleanupPlanView?> ExcludeGroupAsync(Guid ownerId, Guid planId, string groupKey, bool keepSender, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var now = time.GetUtcNow();
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= now)
        {
            return null;
        }

        // A sender already skipped in this preview has already declined in this review.
        // Automatic exclusions (kept senders, protected neighbours) aren't declines.
        var declined = plan.Items.Where(i => i.Declined).Select(i => i.SenderKey).ToHashSet(StringComparer.Ordinal);
        var group = plan.Items.Where(i => i.GroupKey == groupKey && !i.Excluded).ToList();
        if (group.Count == 0)
        {
            return View(plan, now);
        }
        // Always keep applies only to the sender the owner was shown; a semantic group can hold other senders.
        var shownSender = CleanupGrouping.Anchor(group).SenderKey;
        foreach (var item in group)
        {
            item.Excluded = true;
            item.Declined = true;
        }
        foreach (var senderItems in group.Where(i => i.SenderKey.Length > 0).GroupBy(i => i.SenderKey, StringComparer.Ordinal))
        {
            var sender = senderItems.Key;
            var preference = await PreferenceAsync(db, ownerId, plan.MailboxAlias, sender, now, ct);
            if (!declined.Contains(sender))
            {
                preference.DeclinedCleanups++;
            }
            preference.KeepAlways |= keepSender && sender == shownSender;
            await LearnVectorsAsync(db, ownerId, plan.MailboxAlias, sender, senderItems.Select(i => (i.ProviderMessageId, i.ContentVersion)), now, ct);
            if (preference.KeepAlways || preference.IsLearnedKeep)
            {
                // A kept sender's other groups leave the preview too, so the owner never confirms mail that apply would skip.
                foreach (var item in plan.Items.Where(i => i.SenderKey == sender))
                {
                    item.Excluded = true;
                }
            }
        }
        await db.SaveChangesAsync(ct);
        await ExcludeNearKeptAsync(db, plan, ct);
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(plan, now);
    }

    /// <summary>
    /// Copies the current embeddings of a sender's skipped or kept mail into that sender's learned vectors, keeping only
    /// the newest <see cref="InboxKeepVector.MaxPerSender"/>. Nothing is learned for mail that has no current embedding.
    /// </summary>
    private static async Task LearnVectorsAsync(TayOsDbContext db, Guid ownerId, string alias, string sender,
        IEnumerable<(string MessageId, int ContentVersion)> messages, DateTimeOffset now, CancellationToken ct)
    {
        var versions = messages.ToDictionary(m => m.MessageId, m => m.ContentVersion, StringComparer.Ordinal);
        var ids = versions.Keys.ToList();
        var embeddings = (await db.MessageEmbeddings.AsNoTracking()
                .Where(e => e.MailboxAlias == alias && ids.Contains(e.ProviderMessageId)).ToListAsync(ct))
            .Where(e => versions[e.ProviderMessageId] == e.ContentVersion).ToList();
        if (embeddings.Count == 0)
        {
            return;
        }
        // The preference row must exist before its vectors.
        await db.SaveChangesAsync(ct);
        var existing = await db.InboxKeepVectors.Where(k => k.MailboxAlias == alias && k.SenderKey == sender).ToListAsync(ct);
        foreach (var embedding in embeddings)
        {
            var vector = existing.SingleOrDefault(k => k.ProviderMessageId == embedding.ProviderMessageId);
            if (vector is null)
            {
                vector = new InboxKeepVector { OwnerId = ownerId, MailboxAlias = alias, SenderKey = sender, ProviderMessageId = embedding.ProviderMessageId };
                db.InboxKeepVectors.Add(vector);
                existing.Add(vector);
            }
            vector.Model = embedding.Model;
            vector.Dimensions = embedding.Dimensions;
            vector.Vector = embedding.Vector;
            vector.LearnedAtUtc = now;
        }
        db.InboxKeepVectors.RemoveRange(existing.OrderByDescending(k => k.LearnedAtUtc).ThenBy(k => k.ProviderMessageId, StringComparer.Ordinal)
            .Skip(InboxKeepVector.MaxPerSender));
    }

    /// <summary>
    /// Drops still-included items close to a kept sender's learned vectors from a semantic preview, so the owner never
    /// confirms mail that apply would skip. Learned vectors must be saved first.
    /// </summary>
    private static async Task ExcludeNearKeptAsync(TayOsDbContext db, CleanupPlan plan, CancellationToken ct)
    {
        if (CleanupEligibility.Semantic(plan) is not { } semantic)
        {
            return;
        }
        var ids = plan.Items.Where(i => !i.Excluded).Select(i => i.ProviderMessageId).ToList();
        if (ids.Count == 0)
        {
            return;
        }
        var stillEligible = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == plan.MailboxAlias && ids.Contains(m.ProviderMessageId))
            .Where(CleanupEligibility.NotNearKept(db, semantic)).Select(m => m.ProviderMessageId).ToListAsync(ct);
        var eligible = stillEligible.ToHashSet(StringComparer.Ordinal);
        foreach (var item in plan.Items.Where(i => !i.Excluded && !eligible.Contains(i.ProviderMessageId)))
        {
            item.Excluded = true;
        }
    }

    /// <summary>
    /// Always keeps mail from the message's sender in its mailbox, and drops that sender from any unconfirmed plan.
    /// Returns false when the message has no known sender.
    /// </summary>
    public async Task<bool> KeepSenderAsync(Guid ownerId, string alias, string messageId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var sender = await db.InboxMessages.Where(m => m.MailboxAlias == alias && m.ProviderMessageId == messageId)
            .Select(m => new { m.SenderKey, m.ContentVersion }).SingleOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(sender?.SenderKey))
        {
            return false;
        }

        var now = time.GetUtcNow();
        (await PreferenceAsync(db, ownerId, alias, sender.SenderKey, now, ct)).KeepAlways = true;
        await LearnVectorsAsync(db, ownerId, alias, sender.SenderKey, [(messageId, sender.ContentVersion)], now, ct);
        await db.SaveChangesAsync(ct);
        var plans = await db.CleanupPlans.Include(p => p.Items)
            .Where(p => p.MailboxAlias == alias && p.Status == CleanupPlanStatus.Prepared).ToListAsync(ct);
        foreach (var plan in plans)
        {
            foreach (var item in plan.Items.Where(i => i.SenderKey == sender.SenderKey))
            {
                item.Excluded = true;
            }
            await ExcludeNearKeptAsync(db, plan, ct);
            plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<SenderPreferenceView>> ListPreferencesAsync(Guid ownerId, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var preferences = await db.InboxSenderPreferences.AsNoTracking().Where(p => p.MailboxAlias == alias)
            .OrderBy(p => p.SenderKey).ToListAsync(ct);
        return preferences.Select(p => new SenderPreferenceView(p.SenderKey, p.KeepAlways, p.IsLearnedKeep,
            p.ApprovedCleanups, p.DeclinedCleanups)).ToList();
    }

    /// <summary>Forgets what Taylor OS kept or learned for one sender in one mailbox, including its learned vectors.</summary>
    public async Task<bool> ForgetSenderAsync(Guid ownerId, string alias, string senderKey, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.InboxSenderPreferences.Where(p => p.MailboxAlias == alias && p.SenderKey == senderKey)
            .ExecuteDeleteAsync(ct) == 1;
    }

    /// <summary>Forgets every keep rule, learned behavior and learned vector for one mailbox.</summary>
    public async Task<int> ResetPreferencesAsync(Guid ownerId, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.InboxSenderPreferences.Where(p => p.MailboxAlias == alias).ExecuteDeleteAsync(ct);
    }

    private static async Task<InboxSenderPreference> PreferenceAsync(TayOsDbContext db, Guid ownerId, string alias, string sender,
        DateTimeOffset now, CancellationToken ct)
    {
        var preference = db.InboxSenderPreferences.Local.SingleOrDefault(p => p.MailboxAlias == alias && p.SenderKey == sender)
            ?? await db.InboxSenderPreferences.SingleOrDefaultAsync(p => p.MailboxAlias == alias && p.SenderKey == sender, ct);
        if (preference is null)
        {
            preference = new InboxSenderPreference { OwnerId = ownerId, MailboxAlias = alias, SenderKey = sender };
            db.InboxSenderPreferences.Add(preference);
        }
        preference.UpdatedAtUtc = now;
        return preference;
    }
}
