
namespace TayOs.Mail;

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
    internal static async Task<string> ConfirmAsync(TayOsDbContextBase db, MailPlatform platform, Guid planId, string? digest, Guid applyJobId,
        DateTimeOffset now, CancellationToken ct)
    {
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new InvalidOperationException("Prepare a cleanup preview before applying it.");
        if (plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= now)
        {
            throw new InvalidOperationException("This preview was already confirmed or has expired. Prepare a new preview.");
        }
        if (!await platform.Grants(db).AnyAsync(a => a.Alias == plan.MailboxAlias
                && a.Revision == plan.GrantRevision && a.CanMoveMail, ct))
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
    public async Task<CleanupApplyStart> BeginApplyAsync(Guid applyJobId, CleanupLease lease, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        switch (await platform.LockAsync(lease, db, ct))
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
        var briefingCurrent = plan.Source != CleanupPlanSource.Briefing
            || await InboxBriefingStore.IsCurrentPlanAsync(db, cache, platform, plan.Id, ct);
        plan.Status = CleanupPlanStatus.Applying;
        var included = plan.Items.Where(i => !i.Excluded).ToList();
        var ids = included.Select(i => i.ProviderMessageId).ToList();
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var current = await InboxQueries.WithEffectiveAttention(db, platform, db.InboxMessages.AsNoTracking()
                .Where(m => m.MailboxAlias == plan.MailboxAlias && ids.Contains(m.ProviderMessageId)))
            .Select(row => new
            {
                row.Message.ProviderMessageId, row.Message.ContentVersion, row.Message.HandledAtUtc, row.Category, row.Message.Suggestion, row.Message.FolderId,
                Stale = row.Automatic && row.Message.TriageStale,
                Kept = keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey)
            })
            .ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);
        var nearKept = await CleanupEligibility.NearKeptAsync(db, plan, ids, ct);
        var cleanup = platform.AccountMetadata<MailCleanupFeature>(plan.Provider);

        List<CleanupApplyItem> eligible = [];
        var skipped = 0;
        foreach (var item in included)
        {
            current.TryGetValue(item.ProviderMessageId, out var message);
            var reason = !briefingCurrent ? "The Inbox briefing changed after confirmation."
                : message is null ? CleanupEligibility.IneligibleReason(plan, item, null, cleanup)
                : CleanupEligibility.IneligibleReason(plan, item, new(message.ContentVersion, message.HandledAtUtc, message.Category, message.Suggestion, message.Kept,
                    nearKept.Contains(item.ProviderMessageId), message.Stale, message.FolderId), cleanup);
            if (reason is null && cleanup?.FindDestination(item.DestinationId) is { } destination)
            {
                eligible.Add(new(item.ProviderMessageId, item.DestinationId, item.GroupKey, item.UnsubscribeSelected,
                    item.SourceFolderId, destination.CacheEffect));
            }
            else
            {
                item.Outcome = CleanupItemOutcome.Skipped;
                item.OutcomeReason = reason ?? "The destination isn't allowed.";
                if (item.UnsubscribeSelected)
                {
                    item.UnsubscribeOutcome = CleanupUnsubscribeOutcome.Skipped;
                }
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
    public async Task<CleanupStartResult> MarkAttemptingAsync(Guid planId, string messageId, CleanupLease lease, bool retry,
        CancellationToken ct) =>
        (await AuthorizeAttemptAsync(planId, messageId, lease, retry, unsubscribe: false, ct)).Result;

    /// <summary>
    /// Records that the approved one-click unsubscribe of the item's group is about to be sent, and returns its endpoint.
    /// Like a move, it needs this job's lease, the confirmed grant and a message that is still eligible; the preview must
    /// also still be unexpired. Each approval is started at most once, so a sent request is never replayed. Anything that
    /// fails a check is recorded as skipped.
    /// </summary>
    public Task<(CleanupStartResult Result, Uri? Endpoint)> BeginUnsubscribeAsync(Guid planId, string messageId, CleanupLease lease,
        CancellationToken ct) =>
        AuthorizeAttemptAsync(planId, messageId, lease, retry: false, unsubscribe: true, ct);

    private async Task<(CleanupStartResult Result, Uri? Endpoint)> AuthorizeAttemptAsync(Guid planId, string messageId, CleanupLease lease,
        bool retry, bool unsubscribe, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var plan = await db.CleanupPlans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == planId && p.ApplyJobId == lease.JobId, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Applying)
        {
            return (CleanupStartResult.NotConfirmed, null);
        }
        if (!await IsGrantCurrentAsync(db, plan, ct))
        {
            return (CleanupStartResult.ConnectionChanged, null);
        }
        switch (await platform.LockAsync(lease, db, ct))
        {
            case JobLeaseState.Lost: return (CleanupStartResult.LeaseLost, null);
            case JobLeaseState.CancelRequested: return (CleanupStartResult.CancelRequested, null);
        }

        // A retry reauthorizes the same attempt after a rejected token; otherwise the item must be untouched. The unsubscribe
        // is sent before the move, so its message is untouched too, and an approval starts at most once.
        var expected = retry ? CleanupItemOutcome.Attempting : (CleanupItemOutcome?)null;
        var item = await db.CleanupPlanItems
            .SingleOrDefaultAsync(i => i.PlanId == planId && i.ProviderMessageId == messageId && !i.Excluded && i.Outcome == expected
                && (!unsubscribe || i.UnsubscribeSelected && i.UnsubscribeOutcome == null), ct);
        if (item is null)
        {
            return (CleanupStartResult.NotConfirmed, null);
        }

        // Recheck the message now, not only when the run started: the owner may have changed it during earlier moves.
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var current = await InboxQueries.WithEffectiveAttention(db, platform, db.InboxMessages.AsNoTracking()
                .Where(m => m.MailboxAlias == plan.MailboxAlias && m.ProviderMessageId == messageId))
            .Select(row => new CleanupMessageState(row.Message.ContentVersion, row.Message.HandledAtUtc, row.Category, row.Message.Suggestion,
                keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey), false,
                row.Automatic && row.Message.TriageStale, row.Message.FolderId))
            .SingleOrDefaultAsync(ct);
        if (current is not null && (await CleanupEligibility.NearKeptAsync(db, plan, [messageId], ct)).Count > 0)
        {
            current = current with { NearKept = true };
        }
        var reason = (plan.Source != CleanupPlanSource.Briefing || await InboxBriefingStore.IsCurrentPlanAsync(db, cache, platform, plan.Id, ct))
            ? CleanupEligibility.IneligibleReason(plan, item, current, platform.AccountMetadata<MailCleanupFeature>(plan.Provider))
            : "The Inbox briefing changed after confirmation.";
        if (unsubscribe)
        {
            // The move that follows records the item's own outcome; this only decides the request.
            var endpoint = reason is null && plan.ExpiresAtUtc > time.GetUtcNow()
                && item.UnsubscribeStatus == OneClickUnsubscribeStatus.Available
                ? ReadUnsubscribeEndpoint(db.RequiredOwnerId, plan.MailboxAlias, item) : null;
            item.UnsubscribeOutcome = endpoint is null ? CleanupUnsubscribeOutcome.Skipped : CleanupUnsubscribeOutcome.Attempting;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (endpoint is null ? CleanupStartResult.Skipped : CleanupStartResult.Started, endpoint);
        }
        if (reason is not null)
        {
            // A retry already sent a rejected request; that attempt made no change, so it's skipped as well.
            item.Outcome = CleanupItemOutcome.Skipped;
            item.OutcomeReason = reason;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (CleanupStartResult.Skipped, null);
        }

        item.Outcome = CleanupItemOutcome.Attempting;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (CleanupStartResult.Started, null);
    }

    /// <summary>
    /// Records a provider write's outcome and removes its old local membership on success. Outcomes are recorded
    /// even after cancellation, because the provider already acted.
    /// </summary>
    public async Task RecordOutcomeAsync(Guid planId, CleanupApplyItem applied, CleanupItemOutcome outcome, string? reason,
        CancellationToken ct)
    {
        var messageId = applied.MessageId;
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var plan = await db.CleanupPlans.AsNoTracking().Where(p => p.Id == planId).Select(p => new { p.MailboxAlias }).SingleAsync(ct);
        var pending = db.CleanupPlanItems.Where(i => i.PlanId == planId && i.ProviderMessageId == messageId
            && (i.Outcome == null || i.Outcome == CleanupItemOutcome.Attempting));
        var item = outcome == CleanupItemOutcome.Moved ? await pending.AsNoTracking().SingleOrDefaultAsync(ct) : null;
        await pending
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Outcome, outcome)
                .SetProperty(i => i.OutcomeReason, reason == null ? null : InboxText.Clean(reason, 256)), ct);
        if (item is not null)
        {
            var row = await db.InboxMessages.SingleOrDefaultAsync(m => m.MailboxAlias == plan.MailboxAlias && m.ProviderMessageId == messageId
                && m.FolderId == item.SourceFolderId && m.ContentVersion == item.ContentVersion, ct);
            if (row is not null)
            {
                if (applied.ChangesFolderMembership)
                {
                    var removeAll = applied.CacheEffect == MailCleanupCacheEffect.RemoveAll;
                    await db.MailFolderMessages.Where(m => m.MailboxAlias == plan.MailboxAlias && m.ProviderMessageId == messageId
                        && (m.FolderId == item.SourceFolderId || removeAll)).ExecuteDeleteAsync(ct);
                    if (removeAll)
                    {
                        await db.SentMailMessages.Where(m => m.MailboxAlias == plan.MailboxAlias && m.ProviderMessageId == messageId)
                            .ExecuteDeleteAsync(ct);
                    }
                }
                if (applied.CacheEffect == MailCleanupCacheEffect.RemoveSourceAndKeepOtherMemberships
                    && (await WatchedMailIndex.ReadAsync(db, plan.MailboxAlias, [messageId], ct))[messageId].FirstOrDefault() is { } remaining)
                {
                    InboxMessageMerge.ChangeFolder(row, remaining.Message.FolderId, remaining.Name);
                }
                else
                {
                    db.InboxMessages.Remove(row);
                }
                await db.SaveChangesAsync(ct);
                await MessageBodyStore.PurgeOrphansAsync(db, plan.MailboxAlias, ct);
            }
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Finishes the plan: anything never attempted is recorded as skipped with <paramref name="notAttemptedReason"/>,
    /// and each sender with moved mail counts one approved cleanup.
    /// </summary>
    public async Task<CleanupPlanView?> FinishApplyAsync(Guid planId, string notAttemptedReason, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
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
            SkipUnattemptedUnsubscribes(plan);
            foreach (var sender in plan.Items.Where(i => i.Outcome == CleanupItemOutcome.Moved && i.SenderKey.Length > 0)
                         .Select(i => i.SenderKey).Distinct(StringComparer.Ordinal))
            {
                (await PreferenceAsync(db, plan.MailboxAlias, sender, now, ct)).ApprovedCleanups++;
            }
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return View(plan, now);
    }

    private Task<bool> IsGrantCurrentAsync(TayOsDbContextBase db, CleanupPlan plan, CancellationToken ct) =>
        platform.Grants(db).AnyAsync(a => a.Alias == plan.MailboxAlias && a.Revision == plan.GrantRevision && a.CanMoveMail, ct);
}
