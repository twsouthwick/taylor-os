using TayOs.Models;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services;

internal sealed record CleanupGroupView(string Key, string Sender, string Subject, string DestinationId, int Count, bool Excluded,
    int Moved, int Skipped, int Failed, int Unknown, string MatchReason = "");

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

/// <summary>One message an ApplyCleanupPlan job may move after revalidation.</summary>
internal sealed record CleanupApplyItem(string MessageId, string DestinationId, string GroupKey);

internal sealed record CleanupApplyStart(CleanupStartResult Result, Guid PlanId = default, string Provider = "",
    Guid GrantRevision = default, IReadOnlyList<CleanupApplyItem>? Items = null, int Skipped = 0);

/// <summary>
/// Owner-scoped cleanup previews, their confirmation and their outcomes, plus per-mailbox sender keep rules. Only
/// <see cref="BeginApplyAsync"/>, <see cref="MarkAttemptingAsync"/> and <see cref="RecordOutcomeAsync"/> sit on the path
/// to a provider write, and each one rechecks the plan, its confirming job and the connection's grant.
/// </summary>
internal sealed partial class CleanupPlanStore(OwnerScopedDbContextFactory contexts, TimeProvider time, ProtectedCache? cache = null)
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
        if (cache is not null)
        {
            await InboxBriefingStore.ReconcileLegacyCorrectionsLockedAsync(db, ownerId, cache, time, alias, ct);
        }

        var candidates = CleanupEligibility.Candidates(db, alias, semantic);
        var total = await candidates.CountAsync(ct);
        var messages = await candidates.OrderBy(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId).Take(MaxItems)
            .Select(m => new CleanupCandidate(m.ProviderMessageId, m.ContentVersion, m.SenderKey, m.Sender, m.Subject, m.ReceivedAtUtc,
                m.Suggestion))
            .ToListAsync(ct);
        var plan = CleanupPlanBuilder.NewPlan(ownerId, alias, planId, provider!, grantRevision, now, semantic, CleanupPlanSource.Suggestions);
        plan.Omitted = total - messages.Count;
        CleanupPlanBuilder.AddSuggestions(plan, messages);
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
    /// the owner's own <see cref="CleanupEligibility.Eligible"/> mail in this mailbox is included, each message at most once and at most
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
        if (cache is not null)
        {
            await InboxBriefingStore.ReconcileLegacyCorrectionsLockedAsync(db, ownerId, cache, time, alias, ct);
        }

        Dictionary<string, int>? versions = null;
        if (briefingRequest is not null)
        {
            var briefing = cache is null ? null : await InboxBriefingStore.ReadCurrentAsync(db, cache, alias, briefingRequest, ct);
            if (briefing is null)
            {
                return (CleanupBuildResult.BriefingChanged, null, 0);
            }
            var selected = InboxBriefingStore.Selected(briefing, briefingRequest.Scope).ToArray();
            versions = selected.ToDictionary(m => m.Id, m => m.ContentVersion, StringComparer.Ordinal);
            groups = selected.Select(m => new CleanupProposalGroup(
                m.Section == BriefingSection.Junk || briefingRequest.DeleteFyi ? MailSuggestion.Delete : MailSuggestion.Archive,
                "", [m.Id])).ToArray();
        }

        var requested = groups.SelectMany(g => g.MessageIds).Distinct(StringComparer.Ordinal).ToList();
        var eligible = await CleanupEligibility.Eligible(db, alias, semantic).Where(m => requested.Contains(m.ProviderMessageId))
            .Select(m => new CleanupCandidate(m.ProviderMessageId, m.ContentVersion, m.SenderKey, m.Sender, m.Subject, m.ReceivedAtUtc,
                null))
            .ToDictionaryAsync(m => m.ProviderMessageId, StringComparer.Ordinal, ct);
        var plan = CleanupPlanBuilder.NewPlan(ownerId, alias, planId, provider!, grantRevision, now, semantic,
            briefingRequest is null ? CleanupPlanSource.Agent : CleanupPlanSource.Briefing);
        var dropped = CleanupPlanBuilder.AddSelected(plan, groups, eligible, versions);
        return (CleanupBuildResult.Saved, await SavePlanAsync(db, transaction, plan, now, ct), dropped);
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

    private static async Task<CleanupPlanView> SavePlanAsync(TayOsDbContext db,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CleanupPlan plan, DateTimeOffset now, CancellationToken ct)
    {
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        db.CleanupPlans.Add(plan);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(plan, now);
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

    public async Task<CleanupPlanView?> SetBriefingGroupSelectedAsync(Guid owner, string alias, Guid planId,
        string groupKey, bool selected, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
        var now = time.GetUtcNow();
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId
            && p.MailboxAlias == alias && p.Source == CleanupPlanSource.Briefing, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= now
            || !await InboxBriefingStore.IsCurrentPlanAsync(db, cache, planId, ct))
        {
            return null;
        }
        var item = plan.Items.SingleOrDefault(i => i.GroupKey == groupKey && !i.Declined);
        if (item is null)
        {
            return null;
        }
        item.Excluded = !selected;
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
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return View(plan, time.GetUtcNow());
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
                return new CleanupGroupView(g.Key, anchor.Sender, anchor.Subject, anchor.DestinationId, shown.Count, g.All(i => i.Excluded),
                    g.Count(i => i.Outcome == CleanupItemOutcome.Moved), g.Count(i => i.Outcome == CleanupItemOutcome.Skipped),
                    g.Count(i => i.Outcome == CleanupItemOutcome.Failed), g.Count(i => i.Outcome == CleanupItemOutcome.Attempting),
                    reason);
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
