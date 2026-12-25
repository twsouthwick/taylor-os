using Microsoft.AspNetCore.DataProtection;

namespace TayOs.Mail;

/// <summary>Raised when the connection or job changed while a preview checked one-click unsubscribe.</summary>
internal sealed class UnsubscribeCheckStoppedException() : Exception("The preview's connection or job changed.");

/// <summary>
/// Verified one-click unsubscribe for a preview: which message each group checks, the saved checks, the owner's opt-in and
/// the fence before each request. Only a group's newest deleted message carries its unsubscribe state.
/// </summary>
internal sealed partial class CleanupPlanStore
{
    internal const string UnsubscribeField = "unsubscribe";

    /// <summary>
    /// The message checked for each group of deleted mail: the group's newest one the owner hasn't skipped. Groups already
    /// checked, for example by an earlier attempt of the same job, aren't checked again.
    /// </summary>
    public async Task<IReadOnlyList<OneClickUnsubscribeCandidate>> UnsubscribeCandidatesAsync(Guid planId, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var items = await db.CleanupPlanItems.AsNoTracking()
            .Where(i => i.PlanId == planId && i.Action == MailSuggestion.Delete && !i.Declined)
            .Select(i => new { i.GroupKey, i.ProviderMessageId, i.ReceivedAtUtc, i.UnsubscribeStatus })
            .ToListAsync(ct);
        return items.GroupBy(i => i.GroupKey, StringComparer.Ordinal)
            .Where(g => g.All(i => i.UnsubscribeStatus is null))
            .Select(g => g.OrderByDescending(i => i.ReceivedAtUtc).ThenBy(i => i.ProviderMessageId, StringComparer.Ordinal).First())
            .Select(i => new OneClickUnsubscribeCandidate(i.GroupKey, i.ProviderMessageId, i.ReceivedAtUtc))
            .ToList();
    }

    /// <summary>
    /// Runs before each raw read of a check: the preview's job must still hold its lease and the grant must be the one the
    /// preview was built for. Throws <see cref="UnsubscribeCheckStoppedException"/> or, on cancellation, <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task EnsureUnsubscribeCheckCurrentAsync(string alias, Guid grantRevision, JobLease lease, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await platform.Grants(db).AnyAsync(a => a.Alias == alias && a.Revision == grantRevision && a.CanMoveMail, ct))
        {
            throw new UnsubscribeCheckStoppedException();
        }
        switch (await platform.LockAsync(lease, db, ct))
        {
            case JobLeaseState.Lost or JobLeaseState.CancelRequested:
                throw new OperationCanceledException("The cleanup preview was cancelled or lost its lease.");
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Saves each checked group's result on its message while the preview is still prepared, its job holds the lease and
    /// the grant is current. Available endpoints are protected for the owner, mailbox and message. Nothing is selected.
    /// </summary>
    public async Task<CleanupPlanView?> SaveUnsubscribeChecksAsync(Guid planId, JobLease lease,
        IReadOnlyList<(OneClickUnsubscribeCandidate Candidate, OneClickUnsubscribeResult Result)> checks, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var ownerId = db.RequiredOwnerId;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        switch (await platform.LockAsync(lease, db, ct))
        {
            case JobLeaseState.Lost or JobLeaseState.CancelRequested:
                throw new OperationCanceledException("The cleanup preview was cancelled or lost its lease.");
        }
        var now = time.GetUtcNow();
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= now || !await IsGrantCurrentAsync(db, plan, ct))
        {
            return null;
        }

        var items = plan.Items.ToDictionary(i => i.ProviderMessageId, StringComparer.Ordinal);
        foreach (var (candidate, result) in checks)
        {
            if (!items.TryGetValue(candidate.MessageId, out var item) || item.GroupKey != candidate.GroupKey
                || plan.Items.Any(i => i.GroupKey == candidate.GroupKey && i.UnsubscribeStatus is not null))
            {
                continue;
            }
            item.UnsubscribeStatus = result.Status;
            if (result is { Status: OneClickUnsubscribeStatus.Available, Endpoint: { } endpoint, SigningDomain: { } domain })
            {
                if (cache is null)
                {
                    item.UnsubscribeStatus = OneClickUnsubscribeStatus.NotChecked;
                    continue;
                }
                item.UnsubscribeEndpointProtected = cache.ForMailbox(ownerId, plan.MailboxAlias, UnsubscribeField, item.ProviderMessageId)
                    .Protect(endpoint.AbsoluteUri);
                item.UnsubscribeDomain = domain;
            }
        }
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(plan, now);
    }

    /// <summary>
    /// Approves or withdraws one group's verified unsubscribe. Only a prepared, unexpired preview of this mailbox with the
    /// group still included and verified can change; a briefing preview must also still match its briefing.
    /// </summary>
    public async Task<CleanupPlanView?> SetUnsubscribeSelectedAsync(string alias, Guid planId, string groupKey, bool selected,
        CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var now = time.GetUtcNow();
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId && p.MailboxAlias == alias, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= now
            || plan.Source == CleanupPlanSource.Briefing && !await InboxBriefingStore.IsCurrentPlanAsync(db, cache, platform, planId, ct))
        {
            return null;
        }
        var item = plan.Items.SingleOrDefault(i => i.GroupKey == groupKey && i.UnsubscribeStatus == OneClickUnsubscribeStatus.Available
            && i.UnsubscribeEndpointProtected is not null && !i.Excluded && !i.Declined);
        if (item is null)
        {
            return null;
        }
        item.UnsubscribeSelected = selected;
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(plan, now);
    }

    /// <summary>
    /// Revalidates the approved request after its durable receipt checkpoint and immediately before sending. This does
    /// not start another attempt: the existing receipt must still be Attempting.
    /// </summary>
    public async Task<(CleanupStartResult Result, Uri? Endpoint)> AuthorizeUnsubscribeSendAsync(Guid planId, string messageId,
        JobLease lease, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var plan = await db.CleanupPlans.AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == planId && p.ApplyJobId == lease.JobId, ct);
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

        var item = await db.CleanupPlanItems.AsNoTracking().SingleOrDefaultAsync(i =>
            i.PlanId == planId && i.ProviderMessageId == messageId && !i.Excluded && !i.Declined
            && i.UnsubscribeSelected && i.UnsubscribeStatus == OneClickUnsubscribeStatus.Available
            && i.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Attempting && i.Outcome == null, ct);
        if (item is null || plan.ExpiresAtUtc <= time.GetUtcNow())
        {
            return (CleanupStartResult.Skipped, null);
        }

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
        var reason = (plan.Source != CleanupPlanSource.Briefing
            || await InboxBriefingStore.IsCurrentPlanAsync(db, cache, platform, plan.Id, ct))
            ? CleanupEligibility.IneligibleReason(plan, item, current, platform.AccountMetadata<MailCleanupFeature>(plan.Provider))
            : "The Inbox briefing changed after confirmation.";
        var endpoint = reason is null
            ? ReadUnsubscribeEndpoint(db.RequiredOwnerId, plan.MailboxAlias, item)
            : null;
        await transaction.CommitAsync(ct);
        return endpoint is null ? (CleanupStartResult.Skipped, null) : (CleanupStartResult.Started, endpoint);
    }

    /// <summary>
    /// Records the outcome of a request <see cref="BeginUnsubscribeAsync"/> started. Only an attempt in progress changes, so a
    /// recorded result is never overwritten. Recorded even after cancellation, because the request may have been sent.
    /// </summary>
    public async Task RecordUnsubscribeOutcomeAsync(Guid planId, string messageId, CleanupUnsubscribeOutcome outcome, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await db.CleanupPlanItems.Where(i => i.PlanId == planId && i.ProviderMessageId == messageId
                && i.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Attempting)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.UnsubscribeOutcome, outcome), ct);
    }

    // An approval only counts while its group is included.
    private static void ClearExcludedUnsubscribes(CleanupPlan plan)
    {
        foreach (var item in plan.Items.Where(i => i.Excluded && i.UnsubscribeSelected))
        {
            item.UnsubscribeSelected = false;
        }
    }

    // Approved requests that never started are skipped; one in progress stays unknown.
    private static void SkipUnattemptedUnsubscribes(CleanupPlan plan)
    {
        foreach (var item in plan.Items.Where(i => !i.Excluded && i.UnsubscribeSelected && i.UnsubscribeOutcome is null))
        {
            item.UnsubscribeOutcome = CleanupUnsubscribeOutcome.Skipped;
        }
    }

    // The saved endpoint, if it still decrypts for this owner, mailbox and message and still passes the destination policy.
    private Uri? ReadUnsubscribeEndpoint(Guid ownerId, string alias, CleanupPlanItem item) =>
        cache is not null && item.UnsubscribeEndpointProtected is { } stored
        && ProtectedCache.TryUnprotect(cache.ForMailbox(ownerId, alias, UnsubscribeField, item.ProviderMessageId), stored, out var value)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsDefaultPort
        && PublicDestinationPolicy.TryNormalize(uri, requireHttps: true, out var normalized)
            ? normalized : null;

    private static CleanupUnsubscribeView? UnsubscribeView(IEnumerable<CleanupPlanItem> group) =>
        group.FirstOrDefault(i => !i.Excluded && !i.Declined && i.UnsubscribeStatus is not null) is { } item
            ? new CleanupUnsubscribeView(item.UnsubscribeStatus!.Value,
                item.UnsubscribeStatus == OneClickUnsubscribeStatus.Available ? item.UnsubscribeDomain : null,
                item.UnsubscribeSelected && !item.Excluded, item.UnsubscribeOutcome)
            : null;
}
