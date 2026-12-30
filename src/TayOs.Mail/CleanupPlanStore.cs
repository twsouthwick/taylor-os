
namespace TayOs.Mail;

/// <summary>
/// Owner-scoped cleanup previews, their confirmation and their outcomes, plus per-mailbox sender keep rules. Only
/// <see cref="BeginApplyAsync"/>, <see cref="MarkAttemptingAsync"/> and <see cref="RecordOutcomeAsync"/> sit on the path
/// to a provider write, and each one rechecks the plan, its confirming job and the connection's grant.
/// </summary>
internal sealed partial class CleanupPlanStore(ITayOsUser user, TimeProvider time, MailPlatform platform,
    ProtectedCache? cache = null) : ICleanupPlans, ICleanupPlanRuns
{
    internal static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(10);
    internal const int MaxItems = CleanupPlanner.MaxItems;
    internal const int MaxReasonLength = CleanupPlanner.MaxReasonLength;

    public async Task<(CleanupBuildResult Result, CleanupCandidates? Candidates)> ReadCandidatesAsync(string alias,
        Guid grantRevision, SemanticCleanupOptions? semantic, int limit, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var (stop, cleanup) = await ReadableAsync(db, alias, grantRevision, ct);
        if (cleanup is null)
        {
            return (stop, null);
        }
        var candidates = CleanupEligibility.Candidates(db, platform, alias, semantic, cleanup);
        var total = await candidates.CountAsync(ct);
        var messages = await Read(candidates.OrderBy(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId)
            .Take(Math.Clamp(limit, 0, MaxItems))).ToListAsync(ct);
        Dictionary<string, float[]>? vectors = null;
        if (semantic is not null && messages.Count > 1)
        {
            // Only vectors of the current content and model; anything else keeps its exact group.
            var ids = messages.Select(m => m.MessageId).ToList();
            var versions = messages.ToDictionary(m => m.MessageId, m => m.ContentVersion, StringComparer.Ordinal);
            vectors = (await db.MessageEmbeddings.AsNoTracking()
                    .Where(e => e.MailboxAlias == alias && e.Model == semantic.Model && ids.Contains(e.ProviderMessageId))
                    .Select(e => new { e.ProviderMessageId, e.ContentVersion, e.Vector }).ToListAsync(ct))
                .Where(e => versions[e.ProviderMessageId] == e.ContentVersion)
                .ToDictionary(e => e.ProviderMessageId, e => e.Vector, StringComparer.Ordinal);
        }
        return (CleanupBuildResult.Saved, new CleanupCandidates(cleanup, total, messages, vectors));
    }

    public async Task<(CleanupBuildResult Result, CleanupCandidates? Candidates)> ReadEligibleAsync(string alias,
        Guid grantRevision, IReadOnlyCollection<string> messageIds, SemanticCleanupOptions? semantic, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var (stop, cleanup) = await ReadableAsync(db, alias, grantRevision, ct);
        if (cleanup is null)
        {
            return (stop, null);
        }
        var messages = await EligibleAsync(db, alias, semantic, cleanup, messageIds, ct);
        return (CleanupBuildResult.Saved, new CleanupCandidates(cleanup, messages.Count, messages));
    }

    public async Task<(CleanupBuildResult Result, CleanupPlanView? Plan, int Dropped)> SavePlanAsync(string alias,
        Guid planId, Guid grantRevision, CleanupLease lease, CleanupDraft draft, SemanticCleanupOptions? semantic,
        CancellationToken ct)
    {
        if (draft.Source is not (CleanupPlanSource.Suggestions or CleanupPlanSource.Agent))
        {
            throw new ArgumentException("Only suggestion and agent previews are saved from a draft.", nameof(draft));
        }
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        var (stop, existing, provider) = await BeginPlanAsync(db, alias, planId, grantRevision, lease, now, ct);
        if (stop is not null)
        {
            return (stop.Value, existing, 0);
        }
        if (platform.AccountMetadata<MailCleanupFeature>(provider!) is not { } cleanup)
        {
            return (CleanupBuildResult.CleanupNotEnabled, null, 0);
        }
        var (plan, dropped) = await RecheckAsync(db, db.RequiredOwnerId, alias, planId, provider!, grantRevision, now, semantic,
            cleanup, draft, ct);
        return (CleanupBuildResult.Saved, await SavePlanAsync(db, transaction, plan, now, ct), dropped);
    }

    public async Task<(CleanupBuildResult Result, CleanupPlanView? Plan, int Dropped)> SaveBriefingAsync(string alias,
        Guid planId, Guid grantRevision, CleanupLease lease, BriefingCleanupRequest request, CancellationToken ct,
        SemanticCleanupOptions? semantic = null)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = time.GetUtcNow();
        var (stop, existing, provider) = await BeginPlanAsync(db, alias, planId, grantRevision, lease, now, ct);
        if (stop is not null)
        {
            return (stop.Value, existing, 0);
        }
        if (platform.AccountMetadata<MailCleanupFeature>(provider!) is not { } cleanup)
        {
            return (CleanupBuildResult.CleanupNotEnabled, null, 0);
        }
        var briefing = cache is null ? null : await InboxBriefingStore.ReadCurrentAsync(db, cache, platform, alias, request, ct);
        if (briefing is null)
        {
            return (CleanupBuildResult.BriefingChanged, null, 0);
        }
        var selected = InboxBriefingStore.Selected(briefing, request.Scope).ToArray();
        var versions = selected.ToDictionary(m => m.Id, m => m.ContentVersion, StringComparer.Ordinal);
        var groups = selected.Select(m => new CleanupProposalGroup(
            m.Section == BriefingSection.Junk || request.DeleteFyi ? MailSuggestion.Delete : MailSuggestion.Archive,
            "", [m.Id])).ToArray();
        var eligible = await EligibleAsync(db, alias, semantic, cleanup, versions.Keys, ct);
        var draft = CleanupPlanner.Proposal(planId, CleanupPlanSource.Briefing,
            new CleanupCandidates(cleanup, eligible.Count, eligible), groups, versions);
        var (plan, dropped) = await RecheckAsync(db, db.RequiredOwnerId, alias, planId, provider!, grantRevision, now, semantic,
            cleanup, draft, ct);
        return (CleanupBuildResult.Saved, await SavePlanAsync(db, transaction, plan, now, ct), dropped);
    }

    // Reads need the connection the job read, with move access and a provider that supports cleanup.
    private async Task<(CleanupBuildResult Stop, MailCleanupFeature? Cleanup)> ReadableAsync(TayOsDbContextBase db,
        string alias, Guid grantRevision, CancellationToken ct)
    {
        var account = await platform.Grants(db).Where(a => a.Alias == alias).SingleOrDefaultAsync(ct);
        if (account is null || account.Revision != grantRevision)
        {
            return (CleanupBuildResult.ConnectionChanged, null);
        }
        return account.CanMoveMail && platform.AccountMetadata<MailCleanupFeature>(account.Provider) is { } cleanup
            ? (CleanupBuildResult.Saved, cleanup)
            : (CleanupBuildResult.CleanupNotEnabled, null);
    }

    private static IQueryable<CleanupCandidate> Read(IQueryable<InboxMessageRecord> messages) =>
        messages.Select(m => new CleanupCandidate(m.ProviderMessageId, m.ContentVersion, m.SenderKey, m.Sender, m.Subject,
            m.ReceivedAtUtc, m.Suggestion, m.FolderId, m.FolderName));

    private async Task<List<CleanupCandidate>> EligibleAsync(TayOsDbContextBase db, string alias,
        SemanticCleanupOptions? semantic, MailCleanupFeature cleanup, IEnumerable<string> messageIds, CancellationToken ct)
    {
        var ids = messageIds.Distinct(StringComparer.Ordinal).ToList();
        return await Read(CleanupEligibility.Eligible(db, platform, alias, semantic, cleanup)
            .Where(m => ids.Contains(m.ProviderMessageId))).ToListAsync(ct);
    }

    /// <summary>
    /// Under the owner lock, rereads every drafted message and keeps a row only while the message is still eligible at
    /// the drafted content version and folder, the destination is the provider's allowlisted one for the action, a
    /// suggestion preview's action is still the classifier's suggestion, the row matches its group's destination and
    /// folder, and the plan has room. Message details come from the reread, never from the draft.
    /// </summary>
    private async Task<(CleanupPlan Plan, int Dropped)> RecheckAsync(TayOsDbContextBase db, Guid ownerId, string alias,
        Guid planId, string provider, Guid grantRevision, DateTimeOffset now, SemanticCleanupOptions? semantic,
        MailCleanupFeature cleanup, CleanupDraft draft, CancellationToken ct)
    {
        var suggestions = draft.Source == CleanupPlanSource.Suggestions;
        var ids = draft.Items.Select(i => i.MessageId).Distinct(StringComparer.Ordinal).ToList();
        var source = suggestions
            ? CleanupEligibility.Candidates(db, platform, alias, semantic, cleanup)
            : CleanupEligibility.Eligible(db, platform, alias, semantic, cleanup);
        var current = await Read(source.Where(m => ids.Contains(m.ProviderMessageId)))
            .ToDictionaryAsync(m => m.MessageId, StringComparer.Ordinal, ct);
        var plan = new CleanupPlan
        {
            OwnerId = ownerId, Id = planId, MailboxAlias = alias, Provider = provider, GrantRevision = grantRevision,
            Source = draft.Source, Status = CleanupPlanStatus.Prepared, CreatedAtUtc = now, ExpiresAtUtc = now + PreviewLifetime,
            SemanticModel = semantic?.Model, SimilarityThreshold = semantic?.Threshold, Omitted = Math.Max(0, draft.Omitted)
        };
        Dictionary<string, (string Destination, string? Folder)> groups = new(StringComparer.Ordinal);
        var rejected = 0;
        foreach (var row in draft.Items)
        {
            if (plan.Items.Count >= MaxItems || row.GroupKey is not { Length: > 0 and <= 32 }
                || !current.Remove(row.MessageId, out var message) || message.ContentVersion != row.ContentVersion
                || message.FolderId != row.SourceFolderId || CleanupGrouping.Destination(cleanup, row.Action) != row.DestinationId
                || suggestions && message.Suggestion != row.Action
                || groups.TryGetValue(row.GroupKey, out var group) && group != (row.DestinationId, row.SourceFolderId))
            {
                rejected++;
                continue;
            }
            groups[row.GroupKey] = (row.DestinationId, row.SourceFolderId);
            var reason = suggestions ? "" : InboxText.Clean(row.Reason, MaxReasonLength);
            plan.Items.Add(new CleanupPlanItem
            {
                OwnerId = ownerId, PlanId = planId, ProviderMessageId = message.MessageId, ContentVersion = message.ContentVersion,
                Action = row.Action, DestinationId = row.DestinationId, GroupKey = row.GroupKey, SourceFolderId = message.FolderId,
                SourceFolderName = message.FolderName, SenderKey = message.SenderKey, Sender = message.Sender,
                Subject = message.Subject, ReceivedAtUtc = message.ReceivedAtUtc, Reason = reason.Length == 0 ? null : reason,
                Similarity = suggestions && semantic is not null && row.Similarity is >= 0 and <= 1 ? row.Similarity : null
            });
        }
        return (plan, Math.Max(0, draft.Dropped) + rejected);
    }

    // Under the owner lock: the grant must be the one the job read, cleanup enabled and the lease held. A retried attempt
    // returns the plan it already saved. Otherwise any older unconfirmed plan for the mailbox expires.
    private async Task<(CleanupBuildResult? Stop, CleanupPlanView? Existing, string? Provider)> BeginPlanAsync(TayOsDbContextBase db, string alias, Guid planId, Guid grantRevision, CleanupLease lease, DateTimeOffset now, CancellationToken ct)
    {
        await db.LockUserAsync(ct);
        var account = await platform.Grants(db).Where(a => a.Alias == alias).SingleOrDefaultAsync(ct);
        if (account is null || account.Revision != grantRevision)
        {
            return (CleanupBuildResult.ConnectionChanged, null, null);
        }
        if (!account.CanMoveMail)
        {
            return (CleanupBuildResult.CleanupNotEnabled, null, null);
        }
        switch (await platform.LockAsync(lease, db, ct))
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

    private async Task<CleanupPlanView> SavePlanAsync(TayOsDbContextBase db,
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CleanupPlan plan, DateTimeOffset now, CancellationToken ct)
    {
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        db.CleanupPlans.Add(plan);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(plan, now);
    }

    /// <summary>The mailbox's latest plan. An unconfirmed plan past its expiry reads as expired.</summary>
    public async Task<CleanupPlanView?> GetLatestAsync(string alias, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var plan = await db.CleanupPlans.AsNoTracking().Include(p => p.Items)
            .Where(p => p.MailboxAlias == alias).OrderByDescending(p => p.CreatedAtUtc).FirstOrDefaultAsync(ct);
        if (plan is not null && await IsOrphanedAsync(db, plan, ct))
        {
            return await FinalizeOrphanedAsync(plan.Id, ct);
        }
        return plan is null ? null : View(plan, time.GetUtcNow());
    }

    /// <summary>The plan by id, finalizing it first if its apply job ended without finishing it.</summary>
    public async Task<CleanupPlanView?> GetAsync(Guid planId, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var plan = await db.CleanupPlans.AsNoTracking().Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId, ct);
        if (plan is not null && await IsOrphanedAsync(db, plan, ct))
        {
            return await FinalizeOrphanedAsync(plan.Id, ct);
        }
        return plan is null ? null : View(plan, time.GetUtcNow());
    }

    public async Task<CleanupPlanView?> SetBriefingGroupSelectedAsync(string alias, Guid planId,
        string groupKey, bool selected, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        var now = time.GetUtcNow();
        var plan = await db.CleanupPlans.Include(p => p.Items).SingleOrDefaultAsync(p => p.Id == planId
            && p.MailboxAlias == alias && p.Source == CleanupPlanSource.Briefing, ct);
        if (plan is null || plan.Status != CleanupPlanStatus.Prepared || plan.ExpiresAtUtc <= now
            || !await InboxBriefingStore.IsCurrentPlanAsync(db, cache, platform, planId, ct))
        {
            return null;
        }
        var item = plan.Items.SingleOrDefault(i => i.GroupKey == groupKey && !i.Declined);
        if (item is null)
        {
            return null;
        }
        item.Excluded = !selected;
        ClearExcludedUnsubscribes(plan);
        plan.Digest = CleanupGrouping.Digest(plan.Id, plan.GrantRevision, plan.Items);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(plan, now);
    }

    // A confirmed or applying plan whose apply job was cancelled, recovered after losing its worker, or removed.
    private async Task<bool> IsOrphanedAsync(TayOsDbContextBase db, CleanupPlan plan, CancellationToken ct) =>
        plan.Status is CleanupPlanStatus.Confirmed or CleanupPlanStatus.Applying
        && !await platform.Jobs(db).AnyAsync(j => j.Id == plan.ApplyJobId
            && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running), ct);

    // In-flight attempts stay unknown; untouched items are recorded as skipped.
    private async Task<CleanupPlanView?> FinalizeOrphanedAsync(Guid planId, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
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

    private CleanupPlanView View(CleanupPlan plan, DateTimeOffset now)
    {
        var cleanup = platform.AccountMetadata<MailCleanupFeature>(plan.Provider);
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
                var destination = cleanup?.FindDestination(anchor.DestinationId);
                return new CleanupGroupView(g.Key, anchor.Sender, anchor.Subject, anchor.DestinationId, shown.Count, g.All(i => i.Excluded),
                    g.Count(i => i.Outcome == CleanupItemOutcome.Moved), g.Count(i => i.Outcome == CleanupItemOutcome.Skipped),
                    g.Count(i => i.Outcome == CleanupItemOutcome.Failed), g.Count(i => i.Outcome == CleanupItemOutcome.Attempting),
                    reason)
                {
                    Unsubscribe = UnsubscribeView(g),
                    SourceFolderName = anchor.SourceFolderName,
                    DestinationLabel = destination?.Label ?? "Unknown destination",
                    FolderDestinationLabel = anchor.SourceFolderName is null ? null : destination?.FolderLabel,
                };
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
