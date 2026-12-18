using TayOs.Models;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal sealed record CleanupGroupView(string Key, string Sender, string Subject, string DestinationId, int Count, bool Excluded,
    int Moved, int Skipped, int Failed, int Unknown);

internal sealed record CleanupPlanView(Guid Id, string MailboxAlias, CleanupPlanStatus Status, DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc, string Digest, int Omitted, IReadOnlyList<CleanupGroupView> Groups)
{
    public int Included => Groups.Where(g => !g.Excluded).Sum(g => g.Count);
}

internal sealed record SenderPreferenceView(string SenderKey, bool KeepAlways, bool Learned, int Approved, int Declined);

internal enum CleanupBuildResult { Saved, ConnectionChanged, CleanupNotEnabled, CancelRequested, LeaseLost }

internal enum CleanupStartResult { Started, NotConfirmed, ConnectionChanged, CancelRequested, LeaseLost, Skipped }

/// <summary>One message an ApplyCleanupPlan job may move after revalidation.</summary>
internal sealed record CleanupApplyItem(string MessageId, string DestinationId, string GroupKey);

internal sealed record CleanupApplyStart(CleanupStartResult Result, Guid PlanId = default, string Provider = "",
    Guid GrantRevision = default, IReadOnlyList<CleanupApplyItem>? Items = null, int Skipped = 0);

/// <summary>
/// Owner-scoped cleanup previews, their confirmation and their outcomes, plus per-mailbox sender keep rules. Only
/// <see cref="BeginApplyAsync"/>, <see cref="MarkAttemptingAsync"/> and <see cref="RecordOutcomeAsync"/> sit on the path
/// to a provider write, and each one rechecks the plan, its confirming job and the connection's grant.
/// </summary>
internal sealed class CleanupPlanStore(OwnerScopedDbContextFactory contexts, TimeProvider time)
{
    internal static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(10);
    internal const int MaxItems = 200;

    /// <summary>
    /// Saves a preview of the mailbox's suggested cleanup. Needs you, handled and kept mail is never included.
    /// A newer preview expires any older one that is still unconfirmed.
    /// </summary>
    public async Task<(CleanupBuildResult Result, CleanupPlanView? Plan)> BuildAsync(Guid ownerId, string alias, Guid planId,
        Guid grantRevision, JobLease lease, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var account = await db.ConnectedAccounts.AsNoTracking()
            .Where(a => a.ConnectionId == alias).Select(a => new { a.Revision, a.Provider, a.CleanupEnabled }).SingleOrDefaultAsync(ct);
        if (account is null || account.Revision != grantRevision)
        {
            return (CleanupBuildResult.ConnectionChanged, null);
        }
        if (!account.CleanupEnabled)
        {
            return (CleanupBuildResult.CleanupNotEnabled, null);
        }
        switch (await lease.LockAsync(db, ct))
        {
            case JobLeaseState.Lost: return (CleanupBuildResult.LeaseLost, null);
            case JobLeaseState.CancelRequested: return (CleanupBuildResult.CancelRequested, null);
        }

        var now = time.GetUtcNow();
        if (await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct) is { } existing)
        {
            // A retried preview attempt already saved this plan.
            return (CleanupBuildResult.Saved, View(existing, now));
        }

        await db.CleanupPlans.Where(p => p.MailboxAlias == alias && p.Status == CleanupPlanStatus.Prepared)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, CleanupPlanStatus.Expired), ct);

        var candidates = Candidates(db, alias);
        var total = await candidates.CountAsync(ct);
        var messages = await candidates.OrderBy(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId).Take(MaxItems)
            .Select(m => new { m.ProviderMessageId, m.ContentVersion, m.Suggestion, m.SenderKey, m.Sender, m.Subject, m.ReceivedAtUtc })
            .ToListAsync(ct);
        var plan = new CleanupPlan
        {
            OwnerId = ownerId, Id = planId, MailboxAlias = alias, Provider = account.Provider, GrantRevision = grantRevision,
            Status = CleanupPlanStatus.Prepared, CreatedAtUtc = now, ExpiresAtUtc = now + PreviewLifetime,
            Omitted = total - messages.Count
        };
        foreach (var message in messages)
        {
            var destination = CleanupGrouping.Destination(account.Provider, message.Suggestion!.Value);
            if (destination is null)
            {
                continue;
            }
            plan.Items.Add(new CleanupPlanItem
            {
                OwnerId = ownerId, PlanId = planId, ProviderMessageId = message.ProviderMessageId,
                ContentVersion = message.ContentVersion, Action = message.Suggestion.Value, DestinationId = destination,
                GroupKey = CleanupGrouping.GroupKey(message.SenderKey, CleanupGrouping.NormalizeSubject(message.Subject), destination),
                SenderKey = message.SenderKey, Sender = message.Sender, Subject = message.Subject, ReceivedAtUtc = message.ReceivedAtUtc
            });
        }
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        db.CleanupPlans.Add(plan);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (CleanupBuildResult.Saved, View(plan, now));
    }

    // Only classified mail Copilot suggested archiving or deleting. Needs you, handled and kept senders are protected.
    private static IQueryable<InboxMessageRecord> Candidates(TayOsDbContext db, string alias)
    {
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        return db.InboxMessages.Where(m => m.MailboxAlias == alias && m.HandledAtUtc == null && m.Attention == MailCategory.None
            && (m.Suggestion == MailSuggestion.Archive || m.Suggestion == MailSuggestion.Delete)
            && !keeping.Any(p => p.MailboxAlias == m.MailboxAlias && p.SenderKey == m.SenderKey));
    }

    /// <summary>The mailbox's latest plan. An unconfirmed plan past its expiry reads as expired.</summary>
    public async Task<CleanupPlanView?> GetLatestAsync(Guid ownerId, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var plan = await db.CleanupPlans.AsNoTracking().Include(p => p.Items)
            .Where(p => p.MailboxAlias == alias).OrderByDescending(p => p.CreatedAtUtc).FirstOrDefaultAsync(ct);
        if (plan is not null && await IsOrphanedAsync(db, plan, ct))
        {
            return await FinalizeOrphanedAsync(ownerId, plan.Id, ct);
        }
        return plan is null ? null : View(plan, time.GetUtcNow());
    }

    /// <summary>The plan by id, finalizing it first if its apply job ended without finishing it.</summary>
    public async Task<CleanupPlanView?> GetAsync(Guid ownerId, Guid planId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        var plan = await db.CleanupPlans.AsNoTracking().Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct);
        if (plan is not null && await IsOrphanedAsync(db, plan, ct))
        {
            return await FinalizeOrphanedAsync(ownerId, plan.Id, ct);
        }
        return plan is null ? null : View(plan, time.GetUtcNow());
    }

    // A confirmed or applying plan whose apply job was cancelled, recovered after losing its worker, or removed.
    private static async Task<bool> IsOrphanedAsync(TayOsDbContext db, CleanupPlan plan, CancellationToken ct) =>
        plan.Status is CleanupPlanStatus.Confirmed or CleanupPlanStatus.Applying
        && !await db.Jobs.AnyAsync(j => j.Id == plan.ApplyJobId
            && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running), ct);

    // In-flight attempts stay unknown; untouched items are recorded as skipped.
    private async Task<CleanupPlanView?> FinalizeOrphanedAsync(Guid ownerId, Guid planId, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct);
        if (plan is null)
        {
            return null;
        }
        if (await IsOrphanedAsync(db, plan, ct))
        {
            plan.Status = CleanupPlanStatus.Applied;
            foreach (var item in plan.Items.Where(i => !i.Excluded && i.Outcome is null))
            {
                item.Outcome = CleanupItemOutcome.Skipped;
                item.OutcomeReason = "Cleanup stopped before this message.";
            }
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return View(plan, time.GetUtcNow());
    }

    /// <summary>
    /// Removes one group from an unconfirmed plan and records the decline for its sender. With
    /// <paramref name="keepSender"/>, the sender's mail in this mailbox is always left alone. Returns null when the plan
    /// can no longer be changed.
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

        var group = plan.Items.Where(i => i.GroupKey == groupKey && !i.Excluded).ToList();
        foreach (var item in group)
        {
            item.Excluded = true;
        }
        foreach (var sender in group.Select(i => i.SenderKey).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal))
        {
            var preference = await PreferenceAsync(db, ownerId, plan.MailboxAlias, sender, now, ct);
            preference.DeclinedCleanups++;
            preference.KeepAlways |= keepSender;
            if (preference.KeepAlways || preference.IsLearnedKeep)
            {
                // A kept sender's other groups leave the preview too, so the owner never confirms mail that apply would skip.
                foreach (var item in plan.Items.Where(i => i.SenderKey == sender))
                {
                    item.Excluded = true;
                }
            }
        }
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(plan, now);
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
            .Select(m => m.SenderKey).SingleOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(sender))
        {
            return false;
        }

        var now = time.GetUtcNow();
        (await PreferenceAsync(db, ownerId, alias, sender, now, ct)).KeepAlways = true;
        var plans = await db.CleanupPlans.Include(p => p.Items)
            .Where(p => p.MailboxAlias == alias && p.Status == CleanupPlanStatus.Prepared).ToListAsync(ct);
        foreach (var plan in plans)
        {
            foreach (var item in plan.Items.Where(i => i.SenderKey == sender))
            {
                item.Excluded = true;
            }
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

    /// <summary>Forgets what Taylor OS kept or learned for one sender in one mailbox.</summary>
    public async Task<bool> ForgetSenderAsync(Guid ownerId, string alias, string senderKey, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.InboxSenderPreferences.Where(p => p.MailboxAlias == alias && p.SenderKey == senderKey)
            .ExecuteDeleteAsync(ct) == 1;
    }

    /// <summary>Forgets every keep rule and learned behavior for one mailbox.</summary>
    public async Task<int> ResetPreferencesAsync(Guid ownerId, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        return await db.InboxSenderPreferences.Where(p => p.MailboxAlias == alias).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Confirms the exact plan the owner reviewed, inside the caller's owner-locked transaction that queues
    /// <paramref name="applyJobId"/>. Returns the plan's connection, or throws when it can't be confirmed.
    /// </summary>
    internal static async Task<string> ConfirmAsync(TayOsDbContext db, Guid planId, string? digest, Guid applyJobId,
        DateTimeOffset now, CancellationToken ct)
    {
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new InvalidOperationException("Prepare a cleanup preview before applying it.");
        if (plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= now)
        {
            throw new InvalidOperationException("This preview was already confirmed or has expired. Prepare a new preview.");
        }
        if (!await db.ConnectedAccounts.AnyAsync(a => a.ConnectionId == plan.MailboxAlias
                && a.Revision == plan.GrantRevision && a.CleanupEnabled, ct))
        {
            throw new InvalidOperationException("The account changed after this preview. Prepare a new preview.");
        }
        if (!string.Equals(digest, plan.Digest, StringComparison.Ordinal)
            || plan.Digest != CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items))
        {
            throw new InvalidOperationException("The preview changed after you reviewed it. Review it again before applying.");
        }
        if (plan.Items.All(i => i.Excluded))
        {
            throw new InvalidOperationException("Nothing in this preview is selected to clean up.");
        }

        plan.Status = CleanupPlanStatus.Confirmed;
        plan.ConfirmedAtUtc = now;
        plan.ApplyJobId = applyJobId;
        return plan.MailboxAlias;
    }

    /// <summary>
    /// Starts applying the plan this job confirmed, exactly once. Each item is revalidated against the synced Inbox:
    /// anything changed, handled, kept or now needing the owner is skipped and recorded.
    /// </summary>
    public async Task<CleanupApplyStart> BeginApplyAsync(Guid ownerId, Guid applyJobId, JobLease lease, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        switch (await lease.LockAsync(db, ct))
        {
            case JobLeaseState.Lost: return new(CleanupStartResult.LeaseLost);
            case JobLeaseState.CancelRequested: return new(CleanupStartResult.CancelRequested);
        }

        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.ApplyJobId == applyJobId, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Confirmed)
        {
            return new(CleanupStartResult.NotConfirmed);
        }
        if (!await IsGrantCurrentAsync(db, plan, ct))
        {
            plan.Status = CleanupPlanStatus.Expired;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new(CleanupStartResult.ConnectionChanged, plan.Id);
        }

        plan.Status = CleanupPlanStatus.Applying;
        var included = plan.Items.Where(i => !i.Excluded).ToList();
        var ids = included.Select(i => i.ProviderMessageId).ToList();
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var current = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == plan.MailboxAlias && ids.Contains(m.ProviderMessageId))
            .Select(m => new
            {
                m.ProviderMessageId, m.ContentVersion, m.HandledAtUtc, m.Attention, m.Suggestion,
                Kept = keeping.Any(p => p.MailboxAlias == m.MailboxAlias && p.SenderKey == m.SenderKey)
            })
            .ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);

        List<CleanupApplyItem> eligible = [];
        var skipped = 0;
        foreach (var item in included)
        {
            current.TryGetValue(item.ProviderMessageId, out var message);
            var reason = message is null ? IneligibleReason(plan.Provider, item, null)
                : IneligibleReason(plan.Provider, item, new(message.ContentVersion, message.HandledAtUtc, message.Attention, message.Suggestion, message.Kept));
            if (reason is null)
            {
                eligible.Add(new(item.ProviderMessageId, item.DestinationId, item.GroupKey));
            }
            else
            {
                item.Outcome = CleanupItemOutcome.Skipped;
                item.OutcomeReason = reason;
                skipped++;
            }
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(CleanupStartResult.Started, plan.Id, plan.Provider, plan.GrantRevision, eligible, skipped);
    }

    /// <summary>
    /// Records that one provider write is about to start, only while this job still holds its lease and the grant
    /// the plan was confirmed for is current. An attempt left in this state after a failure reads as unknown.
    /// </summary>
    public async Task<CleanupStartResult> MarkAttemptingAsync(Guid ownerId, Guid planId, string messageId, JobLease lease, CancellationToken ct,
        bool retry = false)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var plan = await db.CleanupPlans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == planId && p.ApplyJobId == lease.JobId, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Applying)
        {
            return CleanupStartResult.NotConfirmed;
        }
        if (!await IsGrantCurrentAsync(db, plan, ct))
        {
            return CleanupStartResult.ConnectionChanged;
        }
        switch (await lease.LockAsync(db, ct))
        {
            case JobLeaseState.Lost: return CleanupStartResult.LeaseLost;
            case JobLeaseState.CancelRequested: return CleanupStartResult.CancelRequested;
        }

        // A retry reauthorizes the same attempt after a rejected token; otherwise the item must be untouched.
        var expected = retry ? CleanupItemOutcome.Attempting : (CleanupItemOutcome?)null;
        var item = await db.CleanupPlanItems
            .SingleOrDefaultAsync(i => i.PlanId == planId && i.ProviderMessageId == messageId && !i.Excluded && i.Outcome == expected, ct);
        if (item is null)
        {
            return CleanupStartResult.NotConfirmed;
        }

        // Recheck the message now, not only when the run started: the owner may have changed it during earlier moves.
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var current = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == plan.MailboxAlias && m.ProviderMessageId == messageId)
            .Select(m => new MessageState(m.ContentVersion, m.HandledAtUtc, m.Attention, m.Suggestion,
                keeping.Any(p => p.MailboxAlias == m.MailboxAlias && p.SenderKey == m.SenderKey)))
            .SingleOrDefaultAsync(ct);
        if (IneligibleReason(plan.Provider, item, current) is { } reason)
        {
            // A retry already sent a rejected request; that attempt made no change, so it's skipped as well.
            item.Outcome = CleanupItemOutcome.Skipped;
            item.OutcomeReason = reason;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return CleanupStartResult.Skipped;
        }

        item.Outcome = CleanupItemOutcome.Attempting;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return CleanupStartResult.Started;
    }

    private sealed record MessageState(int ContentVersion, DateTimeOffset? HandledAtUtc, MailCategory? Attention,
        MailSuggestion? Suggestion, bool Kept);

    private static string? IneligibleReason(string provider, CleanupPlanItem item, MessageState? message) =>
        message is null ? "No longer in the synced Inbox."
        : message.ContentVersion != item.ContentVersion ? "Changed since the preview."
        : message.HandledAtUtc is not null ? "Marked handled after the preview."
        : message.Attention != MailCategory.None ? "Now needs you."
        : message.Suggestion is not { } suggestion || CleanupGrouping.Destination(provider, suggestion) != item.DestinationId
            ? "The suggestion changed since the preview."
        : message.Kept ? "You chose to keep this sender."
        : null;

    /// <summary>
    /// Records a provider write's outcome. A moved message leaves the local Inbox copy right away; the next sync
    /// would remove it too. Outcomes are recorded even after cancellation, because the provider already acted.
    /// </summary>
    public async Task RecordOutcomeAsync(Guid ownerId, Guid planId, string messageId, CleanupItemOutcome outcome, string? reason,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var plan = await db.CleanupPlans.AsNoTracking().Where(p => p.Id == planId).Select(p => new { p.MailboxAlias }).SingleAsync(ct);
        await db.CleanupPlanItems.Where(i => i.PlanId == planId && i.ProviderMessageId == messageId
                && (i.Outcome == null || i.Outcome == CleanupItemOutcome.Attempting))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Outcome, outcome)
                .SetProperty(i => i.OutcomeReason, reason == null ? null : InboxText.Clean(reason, 256)), ct);
        if (outcome == CleanupItemOutcome.Moved)
        {
            await db.InboxMessages.Where(m => m.MailboxAlias == plan.MailboxAlias && m.ProviderMessageId == messageId)
                .ExecuteDeleteAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Finishes the plan: anything never attempted is recorded as skipped with <paramref name="notAttemptedReason"/>,
    /// and each sender with moved mail counts one approved cleanup.
    /// </summary>
    public async Task<CleanupPlanView?> FinishApplyAsync(Guid ownerId, Guid planId, string notAttemptedReason, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct);
        if (plan is null)
        {
            return null;
        }

        var now = time.GetUtcNow();
        if (plan.Status == CleanupPlanStatus.Applying)
        {
            plan.Status = CleanupPlanStatus.Applied;
            foreach (var item in plan.Items.Where(i => !i.Excluded && i.Outcome is null))
            {
                item.Outcome = CleanupItemOutcome.Skipped;
                item.OutcomeReason = notAttemptedReason;
            }
            foreach (var sender in plan.Items.Where(i => i.Outcome == CleanupItemOutcome.Moved && i.SenderKey.Length > 0)
                         .Select(i => i.SenderKey).Distinct(StringComparer.Ordinal))
            {
                (await PreferenceAsync(db, ownerId, plan.MailboxAlias, sender, now, ct)).ApprovedCleanups++;
            }
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return View(plan, now);
    }

    private static Task<bool> IsGrantCurrentAsync(TayOsDbContext db, CleanupPlan plan, CancellationToken ct) =>
        db.ConnectedAccounts.AnyAsync(a => a.ConnectionId == plan.MailboxAlias && a.Revision == plan.GrantRevision && a.CleanupEnabled, ct);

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

    internal static CleanupPlanView View(CleanupPlan plan, DateTimeOffset now)
    {
        var status = plan.Status == CleanupPlanStatus.Prepared && plan.ExpiresAtUtc <= now ? CleanupPlanStatus.Expired : plan.Status;
        var groups = plan.Items.GroupBy(i => i.GroupKey, StringComparer.Ordinal)
            .Select(g =>
            {
                var newest = g.OrderByDescending(i => i.ReceivedAtUtc).ThenBy(i => i.ProviderMessageId, StringComparer.Ordinal).First();
                return new CleanupGroupView(g.Key, newest.Sender, newest.Subject, newest.DestinationId, g.Count(), g.All(i => i.Excluded),
                    g.Count(i => i.Outcome == CleanupItemOutcome.Moved), g.Count(i => i.Outcome == CleanupItemOutcome.Skipped),
                    g.Count(i => i.Outcome == CleanupItemOutcome.Failed), g.Count(i => i.Outcome == CleanupItemOutcome.Attempting));
            })
            .OrderBy(g => g.Excluded).ThenByDescending(g => g.Count).ThenBy(g => g.Sender, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        return new CleanupPlanView(plan.Id, plan.MailboxAlias, status, plan.CreatedAtUtc, plan.ExpiresAtUtc, plan.Digest, plan.Omitted, groups);
    }
}
