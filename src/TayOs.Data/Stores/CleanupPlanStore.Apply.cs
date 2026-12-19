using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

/// <summary>
/// The confirm and apply lifecycle: confirmation inside the queueing transaction, the one-time start, the per-message
/// attempt fence, outcomes and the final tally. Every step on the path to a provider write rechecks the plan, its
/// confirming job's lease and the connection's grant.
/// </summary>
internal sealed partial class CleanupPlanStore
{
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
        if (cache is not null)
        {
            await InboxBriefingStore.ReconcileLegacyCorrectionsLockedAsync(db, ownerId, cache, time, plan.MailboxAlias, ct);
        }

        var briefingCurrent = plan.Source != CleanupPlanSource.Briefing
            || await InboxBriefingStore.IsCurrentPlanAsync(db, cache, plan.Id, ct);
        plan.Status = CleanupPlanStatus.Applying;
        var included = plan.Items.Where(i => !i.Excluded).ToList();
        var ids = included.Select(i => i.ProviderMessageId).ToList();
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var current = await InboxQueries.WithEffectiveAttention(db, db.InboxMessages.AsNoTracking()
                .Where(m => m.MailboxAlias == plan.MailboxAlias && ids.Contains(m.ProviderMessageId)))
            .Select(row => new
            {
                row.Message.ProviderMessageId, row.Message.ContentVersion, row.Message.HandledAtUtc, row.Category, row.Message.Suggestion,
                Stale = row.Automatic && row.Message.TriageStale,
                Kept = keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey)
            })
            .ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);
        var nearKept = await CleanupEligibility.NearKeptAsync(db, plan, ids, ct);

        List<CleanupApplyItem> eligible = [];
        var skipped = 0;
        foreach (var item in included)
        {
            current.TryGetValue(item.ProviderMessageId, out var message);
            var reason = !briefingCurrent ? "The Inbox briefing changed after confirmation."
                : message is null ? CleanupEligibility.IneligibleReason(plan, item, null)
                : CleanupEligibility.IneligibleReason(plan, item, new(message.ContentVersion, message.HandledAtUtc, message.Category, message.Suggestion, message.Kept,
                    nearKept.Contains(item.ProviderMessageId), message.Stale));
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
        var current = await InboxQueries.WithEffectiveAttention(db, db.InboxMessages.AsNoTracking()
                .Where(m => m.MailboxAlias == plan.MailboxAlias && m.ProviderMessageId == messageId))
            .Select(row => new CleanupMessageState(row.Message.ContentVersion, row.Message.HandledAtUtc, row.Category, row.Message.Suggestion,
                keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey), false,
                row.Automatic && row.Message.TriageStale))
            .SingleOrDefaultAsync(ct);
        if (current is not null && (await CleanupEligibility.NearKeptAsync(db, plan, [messageId], ct)).Count > 0)
        {
            current = current with { NearKept = true };
        }
        var reason = (plan.Source != CleanupPlanSource.Briefing || await InboxBriefingStore.IsCurrentPlanAsync(db, cache, plan.Id, ct))
            ? CleanupEligibility.IneligibleReason(plan, item, current) : "The Inbox briefing changed after confirmation.";
        if (reason is not null)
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
}
