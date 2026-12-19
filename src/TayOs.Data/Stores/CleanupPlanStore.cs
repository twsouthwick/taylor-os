using System.Linq.Expressions;
using TayOs.Models;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal sealed record CleanupGroupView(string Key, string Sender, string Subject, string DestinationId, int Count, bool Excluded,
    int Moved, int Skipped, int Failed, int Unknown, string MatchReason = "")
{
    public CleanupUnsubscribeView? Unsubscribe { get; init; }
}

internal sealed record CleanupUnsubscribeView(int Available, int Selected, int Succeeded, int Skipped, int Blocked, int Failed, int Unknown);

/// <summary>
/// Turns on meaning-based grouping and neighbour protection for a preview. <paramref name="Threshold"/> is the cosine
/// similarity at or above which mail counts as similar. Without options a preview uses exact patterns only.
/// </summary>
internal sealed record SemanticCleanupOptions(string Model, double Threshold)
{
    public double MaxDistance => 1 - Threshold;
}

internal sealed record CleanupPlanView(Guid Id, string MailboxAlias, CleanupPlanStatus Status, DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc, string Digest, int Omitted, IReadOnlyList<CleanupGroupView> Groups)
{
    public int Included => Groups.Where(g => !g.Excluded).Sum(g => g.Count);
    public CleanupPlanSource Source { get; init; }
}

internal sealed record SenderPreferenceView(string SenderKey, bool KeepAlways, bool Learned, int Approved, int Declined);

/// <summary>One group of an agent's cleanup proposal: what to do with which of the owner's messages, and why.</summary>
internal sealed record CleanupProposalGroup(MailSuggestion Action, string Reason, IReadOnlyList<string> MessageIds);

internal enum CleanupBuildResult { Saved, ConnectionChanged, CleanupNotEnabled, CancelRequested, LeaseLost, BriefingChanged }

internal enum CleanupStartResult { Started, NotConfirmed, ConnectionChanged, CancelRequested, LeaseLost, Skipped }

/// <summary>One message an ApplyCleanupPlan job may act on after revalidation.</summary>
internal sealed record CleanupApplyItem(string MessageId, string DestinationId, string GroupKey, bool UnsubscribeSelected);

internal sealed record CleanupApplyStart(CleanupStartResult Result, Guid PlanId = default, string Provider = "",
    Guid GrantRevision = default, IReadOnlyList<CleanupApplyItem>? Items = null, int Skipped = 0)
{
    public DateTimeOffset ExpiresAtUtc { get; init; }
}

/// <summary>
/// Owner-scoped cleanup previews, their confirmation and their outcomes, plus per-mailbox sender keep rules. Only
/// <see cref="BeginApplyAsync"/>, <see cref="MarkAttemptingAsync"/> and <see cref="RecordOutcomeAsync"/> sit on the path
/// to a provider write, and each one rechecks the plan, its confirming job and the connection's grant.
/// </summary>
internal sealed class CleanupPlanStore(OwnerScopedDbContextFactory contexts, TimeProvider time, ProtectedCache? cache = null)
{
    internal static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(10);
    internal const int MaxItems = 200;

    /// <summary>
    /// Saves a preview of the mailbox's suggested cleanup. Needs you, handled and kept mail is never included.
    /// A newer preview expires any older one that is still unconfirmed. With <paramref name="semantic"/>, exact-pattern
    /// groups that are similar in meaning are joined, and mail close to a kept sender's learned vectors is protected.
    /// </summary>
    public async Task<(CleanupBuildResult Result, CleanupPlanView? Plan)> BuildAsync(Guid ownerId, string alias, Guid planId,
        Guid grantRevision, JobLease lease, CancellationToken ct, SemanticCleanupOptions? semantic = null)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        var (stop, existing, provider) = await BeginPlanAsync(db, ownerId, alias, planId, grantRevision, lease, now, ct);
        if (stop is not null)
        {
            return (stop.Value, existing);
        }

        var candidates = Candidates(db, alias, semantic);
        var total = await candidates.CountAsync(ct);
        var messages = await candidates.OrderBy(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId).Take(MaxItems)
            .Select(m => new { m.ProviderMessageId, m.ContentVersion, m.Suggestion, m.SenderKey, m.Sender, m.Subject, m.ReceivedAtUtc, m.UnsubscribeEndpoint })
            .ToListAsync(ct);
        var plan = NewPlan(ownerId, alias, planId, provider!, grantRevision, now, semantic, CleanupPlanSource.Suggestions);
        plan.Omitted = total - messages.Count;
        foreach (var message in messages)
        {
            var destination = CleanupGrouping.Destination(provider!, message.Suggestion!.Value);
            if (destination is null)
            {
                continue;
            }
            plan.Items.Add(new CleanupPlanItem
            {
                OwnerId = ownerId, PlanId = planId, ProviderMessageId = message.ProviderMessageId,
                ContentVersion = message.ContentVersion, Action = message.Suggestion.Value, DestinationId = destination,
                GroupKey = CleanupGrouping.GroupKey(message.SenderKey, CleanupGrouping.NormalizeSubject(message.Subject), destination),
                SenderKey = message.SenderKey, Sender = message.Sender, Subject = message.Subject, ReceivedAtUtc = message.ReceivedAtUtc,
                UnsubscribeFingerprint = message.Suggestion == MailSuggestion.Delete
                    ? UnsubscribeFingerprint(ownerId, alias, message.ProviderMessageId, message.UnsubscribeEndpoint) : null
            });
        }
        if (semantic is not null && plan.Items.Count > 1)
        {
            // Only vectors of the current content and model; anything else keeps its exact group.
            var ids = plan.Items.Select(i => i.ProviderMessageId).ToList();
            var versions = plan.Items.ToDictionary(i => i.ProviderMessageId, i => i.ContentVersion, StringComparer.Ordinal);
            var vectors = (await db.MessageEmbeddings.AsNoTracking()
                    .Where(e => e.MailboxAlias == alias && e.Model == semantic.Model && ids.Contains(e.ProviderMessageId))
                    .Select(e => new { e.ProviderMessageId, e.ContentVersion, e.Vector }).ToListAsync(ct))
                .Where(e => versions[e.ProviderMessageId] == e.ContentVersion)
                .ToDictionary(e => e.ProviderMessageId, e => e.Vector.ToArray(), StringComparer.Ordinal);
            CleanupGrouping.JoinSimilarGroups(plan.Items, vectors, semantic.Threshold);
        }
        return (CleanupBuildResult.Saved, await SavePlanAsync(db, transaction, plan, now, ct));
    }

    /// <summary>
    /// Saves the plan an agentic cleanup turn proposed, as a preview the owner reviews and confirms like any other. Only
    /// the owner's own <see cref="Eligible"/> mail in this mailbox is included, each message at most once and at most
    /// <see cref="MaxItems"/> in all; anything else the agent named is dropped and counted. Actions are limited to archive
    /// and delete, which map to the same allowlisted destinations. Nothing is written to the provider.
    /// </summary>
    public Task<(CleanupBuildResult Result, CleanupPlanView? Plan, int Dropped)> SaveProposalAsync(Guid ownerId, string alias,
        Guid planId, Guid grantRevision, JobLease lease, IReadOnlyList<CleanupProposalGroup> groups, CancellationToken ct,
        SemanticCleanupOptions? semantic = null) =>
        SaveSelectedAsync(ownerId, alias, planId, grantRevision, lease, groups, ct, semantic, null);

    public Task<(CleanupBuildResult Result, CleanupPlanView? Plan, int Dropped)> SaveBriefingAsync(Guid ownerId, string alias,
        Guid planId, Guid grantRevision, JobLease lease, BriefingCleanupRequest request, CancellationToken ct,
        SemanticCleanupOptions? semantic = null) =>
        SaveSelectedAsync(ownerId, alias, planId, grantRevision, lease, [], ct, semantic, request);

    private async Task<(CleanupBuildResult Result, CleanupPlanView? Plan, int Dropped)> SaveSelectedAsync(Guid ownerId, string alias,
        Guid planId, Guid grantRevision, JobLease lease, IReadOnlyList<CleanupProposalGroup> groups, CancellationToken ct,
        SemanticCleanupOptions? semantic, BriefingCleanupRequest? briefingRequest)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        var (stop, existing, provider) = await BeginPlanAsync(db, ownerId, alias, planId, grantRevision, lease, now, ct);
        if (stop is not null)
        {
            return (stop.Value, existing, 0);
        }

        Dictionary<string, BriefingMessage>? briefingMessages = null;
        if (briefingRequest is not null)
        {
            var briefing = cache is null ? null : await InboxBriefingStore.ReadCurrentAsync(db, cache, alias, briefingRequest, ct);
            if (briefing is null)
            {
                return (CleanupBuildResult.BriefingChanged, null, 0);
            }
            var selected = InboxBriefingStore.Selected(briefing, briefingRequest.Scope).ToArray();
            briefingMessages = selected.ToDictionary(m => m.Id, StringComparer.Ordinal);
            groups = selected.Select(m => new CleanupProposalGroup(
                m.Section == BriefingSection.Junk || briefingRequest.DeleteFyi ? MailSuggestion.Delete : MailSuggestion.Archive,
                "", [m.Id])).ToArray();
        }

        var requested = groups.SelectMany(g => g.MessageIds).Distinct(StringComparer.Ordinal).ToList();
        var eligible = await Eligible(db, alias, semantic).Where(m => requested.Contains(m.ProviderMessageId))
            .Select(m => new { m.ProviderMessageId, m.ContentVersion, m.SenderKey, m.Sender, m.Subject, m.ReceivedAtUtc, m.UnsubscribeEndpoint })
            .ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);
        var plan = NewPlan(ownerId, alias, planId, provider!, grantRevision, now, semantic,
            briefingRequest is null ? CleanupPlanSource.Agent : CleanupPlanSource.Briefing);
        var named = 0;
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            var destination = CleanupGrouping.Destination(provider!, group.Action);
            var reason = InboxText.Clean(group.Reason, MaxReasonLength);
            foreach (var id in group.MessageIds)
            {
                named++;
                if (destination is null || plan.Items.Count >= MaxItems || !eligible.Remove(id, out var message)
                    || briefingMessages is not null && briefingMessages[id].ContentVersion != message.ContentVersion)
                {
                    continue;
                }
                plan.Items.Add(new CleanupPlanItem
                {
                    OwnerId = ownerId, PlanId = planId, ProviderMessageId = message.ProviderMessageId,
                    ContentVersion = message.ContentVersion, Action = group.Action, DestinationId = destination,
                    GroupKey = CleanupGrouping.GroupKey($"agent:{planId:N}", index.ToString(System.Globalization.CultureInfo.InvariantCulture), destination),
                    SenderKey = message.SenderKey, Sender = message.Sender, Subject = message.Subject,
                    ReceivedAtUtc = message.ReceivedAtUtc, Reason = reason.Length == 0 ? null : reason,
                    UnsubscribeFingerprint = briefingMessages?[id].Section == BriefingSection.Junk
                        ? UnsubscribeFingerprint(ownerId, alias, id, message.UnsubscribeEndpoint) : null
                });
            }
        }
        return (CleanupBuildResult.Saved, await SavePlanAsync(db, transaction, plan, now, ct), named - plan.Items.Count);
    }

    internal const int MaxReasonLength = 200;

    // Under the owner lock: the grant must be the one the job read, cleanup enabled and the lease held. A retried attempt
    // returns the plan it already saved. Otherwise any older unconfirmed plan for the mailbox expires.
    private static async Task<(CleanupBuildResult? Stop, CleanupPlanView? Existing, string? Provider)> BeginPlanAsync(TayOsDbContext db,
        Guid ownerId, string alias, Guid planId, Guid grantRevision, JobLease lease, DateTimeOffset now, CancellationToken ct)
    {
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var account = await db.ConnectedAccounts.AsNoTracking()
            .Where(a => a.ConnectionId == alias).Select(a => new { a.Revision, a.Provider, a.CleanupEnabled }).SingleOrDefaultAsync(ct);
        if (account is null || account.Revision != grantRevision)
        {
            return (CleanupBuildResult.ConnectionChanged, null, null);
        }
        if (!account.CleanupEnabled)
        {
            return (CleanupBuildResult.CleanupNotEnabled, null, null);
        }
        switch (await lease.LockAsync(db, ct))
        {
            case JobLeaseState.Lost: return (CleanupBuildResult.LeaseLost, null, null);
            case JobLeaseState.CancelRequested: return (CleanupBuildResult.CancelRequested, null, null);
        }

        if (await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct) is { } existing)
        {
            return (CleanupBuildResult.Saved, View(existing, now), null);
        }

        await db.CleanupPlans.Where(p => p.MailboxAlias == alias && p.Status == CleanupPlanStatus.Prepared)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, CleanupPlanStatus.Expired), ct);
        return (null, null, account.Provider);
    }

    private static CleanupPlan NewPlan(Guid ownerId, string alias, Guid planId, string provider, Guid grantRevision,
        DateTimeOffset now, SemanticCleanupOptions? semantic, CleanupPlanSource source) => new()
    {
        OwnerId = ownerId, Id = planId, MailboxAlias = alias, Provider = provider, GrantRevision = grantRevision, Source = source,
        Status = CleanupPlanStatus.Prepared, CreatedAtUtc = now, ExpiresAtUtc = now + PreviewLifetime,
        SemanticModel = semantic?.Model, SimilarityThreshold = semantic?.Threshold
    };

    private static async Task<CleanupPlanView> SavePlanAsync(TayOsDbContext db,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CleanupPlan plan, DateTimeOffset now, CancellationToken ct)
    {
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        db.CleanupPlans.Add(plan);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(plan, now);
    }

    // Only classified mail Copilot suggested archiving or deleting. Needs you, handled and kept senders are protected,
    // and with semantic options so is mail close to a kept sender's learned vectors.
    private static IQueryable<InboxMessageRecord> Candidates(TayOsDbContext db, string alias, SemanticCleanupOptions? semantic) =>
        Eligible(db, alias, semantic).Where(m => m.Suggestion == MailSuggestion.Archive || m.Suggestion == MailSuggestion.Delete);

    /// <summary>
    /// Mail any cleanup plan may include: classified as needing nothing from the owner, not handled, not from a kept
    /// sender and, with semantic options, not close to a kept sender's learned vectors. Agentic cleanup sees and proposes
    /// only this mail, whatever the classifier suggested.
    /// </summary>
    internal static IQueryable<InboxMessageRecord> Eligible(TayOsDbContext db, string alias, SemanticCleanupOptions? semantic)
    {
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var candidates = db.InboxMessages.Where(m => m.MailboxAlias == alias && m.ClassifiedAtUtc != null && m.HandledAtUtc == null
            && m.Attention == MailCategory.None
            && !keeping.Any(p => p.MailboxAlias == m.MailboxAlias && p.SenderKey == m.SenderKey));
        return semantic is null ? candidates : candidates.Where(NotNearKept(db, semantic));
    }

    /// <summary>
    /// Excludes messages whose current embedding is at least the threshold similar to a learned vector of a sender the
    /// owner keeps in the same mailbox. Vectors of another model or size never match.
    /// </summary>
    private static Expression<Func<InboxMessageRecord, bool>> NotNearKept(TayOsDbContext db, SemanticCleanupOptions semantic)
    {
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var embeddings = db.MessageEmbeddings;
        var kept = db.InboxKeepVectors.Where(k => k.Model == semantic.Model
            && keeping.Any(p => p.MailboxAlias == k.MailboxAlias && p.SenderKey == k.SenderKey));
        var model = semantic.Model;
        var maxDistance = semantic.MaxDistance;
        // The CASE keeps PostgreSQL from comparing vectors of different sizes, which it rejects.
        return m => !embeddings.Any(e => e.MailboxAlias == m.MailboxAlias && e.ProviderMessageId == m.ProviderMessageId
            && e.ContentVersion == m.ContentVersion && e.Model == model
            && kept.Any(k => k.MailboxAlias == e.MailboxAlias
                && (k.Dimensions == e.Dimensions ? k.Vector.CosineDistance(e.Vector) : 2.0) <= maxDistance));
    }

    private static SemanticCleanupOptions? Semantic(CleanupPlan plan) =>
        plan.SemanticModel is { } model && plan.SimilarityThreshold is { } threshold ? new(model, threshold) : null;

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

    public Task<CleanupPlanView?> SetBriefingGroupSelectedAsync(Guid owner, string alias, Guid planId,
        string groupKey, bool selected, CancellationToken ct) =>
        SetGroupSelectionAsync(owner, alias, planId, groupKey, selected, unsubscribe: false, ct);

    public Task<CleanupPlanView?> SetUnsubscribeSelectedAsync(Guid owner, string alias, Guid planId, string groupKey,
        bool selected, CancellationToken ct) =>
        SetGroupSelectionAsync(owner, alias, planId, groupKey, selected, unsubscribe: true, ct);

    private async Task<CleanupPlanView?> SetGroupSelectionAsync(Guid owner, string alias, Guid planId,
        string groupKey, bool selected, bool unsubscribe, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
        var now = time.GetUtcNow();
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId
            && p.MailboxAlias == alias, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= now
            || (plan.Source == CleanupPlanSource.Briefing && !await InboxBriefingStore.IsCurrentPlanAsync(db, cache, planId, ct))
            || (unsubscribe ? plan.Source == CleanupPlanSource.Agent : plan.Source != CleanupPlanSource.Briefing))
        {
            return null;
        }
        var items = plan.Items.Where(i => i.GroupKey == groupKey && !i.Declined
            && (!unsubscribe || !i.Excluded && i.UnsubscribeFingerprint != null)).ToList();
        if (items.Count == 0)
        {
            return null;
        }
        foreach (var item in items)
        {
            if (unsubscribe)
            {
                item.UnsubscribeSelected = selected;
            }
            else
            {
                item.Excluded = !selected;
                if (!selected) item.UnsubscribeSelected = false;
            }
        }
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(plan, now);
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
            SkipUnattemptedUnsubscribes(plan);
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return View(plan, time.GetUtcNow());
    }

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
        if (Semantic(plan) is not { } semantic)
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
            .Where(NotNearKept(db, semantic)).Select(m => m.ProviderMessageId).ToListAsync(ct);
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

        var briefingCurrent = plan.Source != CleanupPlanSource.Briefing
            || await InboxBriefingStore.IsCurrentPlanAsync(db, cache, plan.Id, ct);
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
        var nearKept = await NearKeptAsync(db, plan, ids, ct);

        List<CleanupApplyItem> eligible = [];
        var skipped = 0;
        foreach (var item in included)
        {
            current.TryGetValue(item.ProviderMessageId, out var message);
            var reason = !briefingCurrent ? "The Inbox briefing changed after confirmation."
                : message is null ? IneligibleReason(plan, item, null)
                : IneligibleReason(plan, item, new(message.ContentVersion, message.HandledAtUtc, message.Attention, message.Suggestion, message.Kept,
                    nearKept.Contains(item.ProviderMessageId)));
            if (reason is null)
            {
                eligible.Add(new(item.ProviderMessageId, item.DestinationId, item.GroupKey, item.UnsubscribeSelected));
            }
            else
            {
                item.Outcome = CleanupItemOutcome.Skipped;
                item.OutcomeReason = reason;
                if (item.UnsubscribeSelected) item.UnsubscribeOutcome = CleanupUnsubscribeOutcome.Skipped;
                skipped++;
            }
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(CleanupStartResult.Started, plan.Id, plan.Provider, plan.GrantRevision, eligible, skipped)
        {
            ExpiresAtUtc = plan.ExpiresAtUtc
        };
    }

    /// <summary>
    /// Records that one provider write is about to start, only while this job still holds its lease and the grant
    /// the plan was confirmed for is current. An attempt left in this state after a failure reads as unknown.
    /// </summary>
    public async Task<CleanupStartResult> MarkAttemptingAsync(Guid ownerId, Guid planId, string messageId, JobLease lease, CancellationToken ct,
        bool retry = false) =>
        (await AuthorizeAttemptAsync(ownerId, planId, messageId, lease, retry, unsubscribe: false, ct)).Result;

    public Task<(CleanupStartResult Result, Uri? Endpoint)> BeginUnsubscribeAsync(Guid ownerId, Guid planId, string messageId,
        JobLease lease, CancellationToken ct) =>
        AuthorizeAttemptAsync(ownerId, planId, messageId, lease, retry: false, unsubscribe: true, ct);

    private async Task<(CleanupStartResult Result, Uri? Endpoint)> AuthorizeAttemptAsync(Guid ownerId, Guid planId, string messageId,
        JobLease lease, bool retry, bool unsubscribe, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, ownerId, ct);
        var plan = await db.CleanupPlans.AsNoTracking().SingleOrDefaultAsync(p => p.Id == planId && p.ApplyJobId == lease.JobId, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Applying)
        {
            return (CleanupStartResult.NotConfirmed, null);
        }
        if (!await IsGrantCurrentAsync(db, plan, ct))
        {
            return (CleanupStartResult.ConnectionChanged, null);
        }
        switch (await lease.LockAsync(db, ct))
        {
            case JobLeaseState.Lost: return (CleanupStartResult.LeaseLost, null);
            case JobLeaseState.CancelRequested: return (CleanupStartResult.CancelRequested, null);
        }

        // A retry reauthorizes the same attempt after a rejected token; otherwise the item must be untouched.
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
        var current = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == plan.MailboxAlias && m.ProviderMessageId == messageId)
            .Select(m => new MessageState(m.ContentVersion, m.HandledAtUtc, m.Attention, m.Suggestion,
                keeping.Any(p => p.MailboxAlias == m.MailboxAlias && p.SenderKey == m.SenderKey), false,
                unsubscribe ? m.UnsubscribeEndpoint : null))
            .SingleOrDefaultAsync(ct);
        if (current is not null && (await NearKeptAsync(db, plan, [messageId], ct)).Count > 0)
        {
            current = current with { NearKept = true };
        }
        var reason = (plan.Source != CleanupPlanSource.Briefing || await InboxBriefingStore.IsCurrentPlanAsync(db, cache, plan.Id, ct))
            ? IneligibleReason(plan, item, current) : "The Inbox briefing changed after confirmation.";
        Uri? endpoint = null;
        if (unsubscribe)
        {
            var stored = current?.UnsubscribeEndpoint;
            if (reason is null && plan.ExpiresAtUtc > time.GetUtcNow()
                && item.Action == MailSuggestion.Delete && plan.Source != CleanupPlanSource.Agent
                && stored is not null && item.UnsubscribeFingerprint == CleanupGrouping.Hash(stored))
            {
                endpoint = ReadUnsubscribeEndpoint(ownerId, plan.MailboxAlias, messageId, stored);
            }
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

    private sealed record MessageState(int ContentVersion, DateTimeOffset? HandledAtUtc, MailCategory? Attention,
        MailSuggestion? Suggestion, bool Kept, bool NearKept, string? UnsubscribeEndpoint = null);

    private string? UnsubscribeFingerprint(Guid owner, string alias, string id, string? stored) =>
        stored is not null && ReadUnsubscribeEndpoint(owner, alias, id, stored) is not null ? CleanupGrouping.Hash(stored) : null;

    private Uri? ReadUnsubscribeEndpoint(Guid owner, string alias, string id, string stored) =>
        cache is not null && ProtectedCache.TryUnprotect(cache.ForMailbox(owner, alias, InboxStore.UnsubscribeField, id), stored, out var value)
            && Uri.TryCreate(value, UriKind.Absolute, out var endpoint)
            && InboxUnsubscribe.TryNormalize(endpoint, out var normalized)
            ? normalized : null;

    public async Task RecordUnsubscribeOutcomeAsync(Guid owner, Guid planId, string messageId, CleanupUnsubscribeOutcome outcome,
        CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        await db.CleanupPlanItems.Where(i => i.PlanId == planId && i.ProviderMessageId == messageId
                && i.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Attempting)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.UnsubscribeOutcome, outcome), ct);
    }

    // Messages a semantic plan must now leave alone because they're close to a kept sender's learned vectors.
    private static async Task<HashSet<string>> NearKeptAsync(TayOsDbContext db, CleanupPlan plan, List<string> ids, CancellationToken ct)
    {
        if (Semantic(plan) is not { } semantic || ids.Count == 0)
        {
            return [];
        }
        var notNear = await db.InboxMessages.AsNoTracking()
            .Where(m => m.MailboxAlias == plan.MailboxAlias && ids.Contains(m.ProviderMessageId))
            .Where(NotNearKept(db, semantic)).Select(m => m.ProviderMessageId).ToListAsync(ct);
        return ids.Except(notNear, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
    }

    private static string? IneligibleReason(CleanupPlan plan, CleanupPlanItem item, MessageState? message) =>
        message is null ? "No longer in the synced Inbox."
        : message.ContentVersion != item.ContentVersion ? "Changed since the preview."
        : message.HandledAtUtc is not null ? "Marked handled after the preview."
        : message.Attention != MailCategory.None ? "Now needs you."
        // Agent and briefing plans may choose an action other than the suggestion, but never another destination.
        : plan.Source is CleanupPlanSource.Agent or CleanupPlanSource.Briefing
            ? CleanupGrouping.Destination(plan.Provider, item.Action) != item.DestinationId ? "The destination isn't allowed." : KeptReason(message)
        : message.Suggestion is not { } suggestion || CleanupGrouping.Destination(plan.Provider, suggestion) != item.DestinationId
            ? "The suggestion changed since the preview."
        : KeptReason(message);

    private static string? KeptReason(MessageState message) =>
        message.Kept ? "You chose to keep this sender."
        : message.NearKept ? "Similar to mail you chose to keep."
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
            SkipUnattemptedUnsubscribes(plan);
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

    private static void SkipUnattemptedUnsubscribes(CleanupPlan plan)
    {
        foreach (var item in plan.Items.Where(i => !i.Excluded && i.UnsubscribeSelected && i.UnsubscribeOutcome is null))
        {
            item.UnsubscribeOutcome = CleanupUnsubscribeOutcome.Skipped;
        }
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

    internal static CleanupPlanView View(CleanupPlan plan, DateTimeOffset now)
    {
        var status = plan.Status == CleanupPlanStatus.Prepared && plan.ExpiresAtUtc <= now ? CleanupPlanStatus.Expired : plan.Status;
        var groups = plan.Items.GroupBy(i => i.GroupKey, StringComparer.Ordinal)
            .Select(g =>
            {
                // Count, name and explain only what's still selected; a fully skipped group describes what was skipped.
                var shown = g.Any(i => !i.Excluded) ? g.Where(i => !i.Excluded).ToList() : g.ToList();
                var anchor = CleanupGrouping.Anchor(shown);
                var similar = shown.Where(i => i.Similarity is not null).ToList();
                var reason = plan.Source == CleanupPlanSource.Agent
                    ? CleanupGrouping.AgentReason(shown.Select(i => i.Reason).FirstOrDefault(r => r is not null))
                    : CleanupGrouping.MatchReason(shown.Count - similar.Count, similar.Count, similar.Count == 0 ? null : similar.Min(i => i.Similarity));
                var unsubscribe = plan.Source != CleanupPlanSource.Agent && anchor.Action == MailSuggestion.Delete
                    ? new CleanupUnsubscribeView(shown.Count(i => i.UnsubscribeFingerprint is not null),
                        shown.Count(i => i.UnsubscribeSelected), shown.Count(i => i.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Succeeded),
                        shown.Count(i => i.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Skipped),
                        shown.Count(i => i.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Blocked),
                        shown.Count(i => i.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Failed),
                        shown.Count(i => i.UnsubscribeOutcome == CleanupUnsubscribeOutcome.Attempting))
                    : null;
                return new CleanupGroupView(g.Key, anchor.Sender, anchor.Subject, anchor.DestinationId, shown.Count, g.All(i => i.Excluded),
                    g.Count(i => i.Outcome == CleanupItemOutcome.Moved), g.Count(i => i.Outcome == CleanupItemOutcome.Skipped),
                    g.Count(i => i.Outcome == CleanupItemOutcome.Failed), g.Count(i => i.Outcome == CleanupItemOutcome.Attempting),
                    reason) { Unsubscribe = unsubscribe };
            })
            .OrderBy(g => g.Excluded).ThenByDescending(g => g.Count).ThenBy(g => g.Sender, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        return new CleanupPlanView(plan.Id, plan.MailboxAlias, status, plan.CreatedAtUtc, plan.ExpiresAtUtc, plan.Digest, plan.Omitted, groups)
        {
            Source = plan.Source
        };
    }
}
