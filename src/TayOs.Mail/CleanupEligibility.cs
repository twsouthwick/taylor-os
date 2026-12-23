using System.Linq.Expressions;

namespace TayOs.Mail;

/// <summary>The synced state of one planned message when apply revalidates it.</summary>
internal sealed record CleanupMessageState(int ContentVersion, DateTimeOffset? HandledAtUtc, MailCategory? Attention,
    MailSuggestion? Suggestion, bool Kept, bool NearKept, bool Stale, string? FolderId);

/// <summary>
/// Which mail a cleanup plan may include, and why a planned message must be skipped when it is applied. Building a
/// preview, agentic cleanup and the Inbox briefing share <see cref="Eligible"/>; apply rechecks each item with
/// <see cref="IneligibleReason"/>.
/// </summary>
internal static class CleanupEligibility
{
    // Only classified mail Copilot suggested archiving or deleting. Needs you, handled and kept senders are protected,
    // and with semantic options so is mail close to a kept sender's learned vectors.
    internal static IQueryable<InboxMessageRecord> Candidates(TayOsDbContextBase db, MailPlatform platform, string alias,
        SemanticCleanupOptions? semantic, MailCleanupFeature feature) =>
        Eligible(db, platform, alias, semantic, feature).Where(m => m.Suggestion == MailSuggestion.Archive || m.Suggestion == MailSuggestion.Delete);

    internal static async Task<IQueryable<InboxMessageRecord>> EligibleAsync(TayOsDbContextBase db, MailPlatform platform,
        string alias, SemanticCleanupOptions? semantic, CancellationToken ct)
    {
        var provider = await platform.Mailboxes(db).Where(m => m.Alias == alias).Select(m => m.Provider).SingleOrDefaultAsync(ct);
        return Eligible(db, platform, alias, semantic, provider is null ? null : platform.AccountMetadata<MailCleanupFeature>(provider));
    }

    /// <summary>
    /// Mail any cleanup plan may include: classified as needing nothing from the owner, not handled, not from a kept
    /// sender and, with semantic options, not close to a kept sender's learned vectors. Agentic cleanup sees and proposes
    /// only this mail, whatever the classifier suggested.
    /// </summary>
    internal static IQueryable<InboxMessageRecord> Eligible(TayOsDbContextBase db, MailPlatform platform, string alias,
        SemanticCleanupOptions? semantic, MailCleanupFeature? feature)
    {
        var keeping = InboxSenderPreference.Keeping(db.InboxSenderPreferences);
        var excludedFolder = feature?.ExcludedFolderId;
        var candidates = InboxQueries.WithEffectiveAttention(db, platform, db.InboxMessages.Where(m =>
                m.MailboxAlias == alias && m.ClassifiedAtUtc != null && m.HandledAtUtc == null
                && (excludedFolder == null || m.FolderId != excludedFolder)))
            .Where(row => row.Category == MailCategory.None && (!row.Automatic || !row.Message.TriageStale)
                && !keeping.Any(p => p.MailboxAlias == row.Message.MailboxAlias && p.SenderKey == row.Message.SenderKey))
            .Select(row => row.Message);
        return semantic is null ? candidates : candidates.Where(NotNearKept(db, semantic));
    }

    /// <summary>
    /// Excludes messages whose current embedding is at least the threshold similar to a learned vector of a sender the
    /// owner keeps in the same mailbox. Vectors of another model or size never match.
    /// </summary>
    internal static Expression<Func<InboxMessageRecord, bool>> NotNearKept(TayOsDbContextBase db, SemanticCleanupOptions semantic)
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
                && (k.Dimensions == e.Dimensions ? IDatabaseVectorQueries.CosineDistance(k.Vector, e.Vector) : 2.0) <= maxDistance));
    }

    internal static SemanticCleanupOptions? Semantic(CleanupPlan plan) =>
        plan.SemanticModel is { } model && plan.SimilarityThreshold is { } threshold ? new(model, threshold) : null;

    // Messages a semantic plan must now leave alone because they're close to a kept sender's learned vectors.
    internal static async Task<HashSet<string>> NearKeptAsync(TayOsDbContextBase db, CleanupPlan plan, List<string> ids, CancellationToken ct)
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

    internal static string? IneligibleReason(CleanupPlan plan, CleanupPlanItem item, CleanupMessageState? message, MailCleanupFeature? feature) =>
        message is null || message.FolderId != item.SourceFolderId ? "No longer in the expected folder."
        : message.ContentVersion != item.ContentVersion ? "Changed since the preview."
        : message.HandledAtUtc is not null ? "Marked handled after the preview."
        : message.Attention == MailCategory.NotForMe ? "Marked as not for you after the preview."
        : message.Attention != MailCategory.None ? "Now needs you."
        : message.Stale ? "The conversation needs to be checked again."
        // Agent and briefing plans may choose an action other than the suggestion, but never another destination.
        : plan.Source is CleanupPlanSource.Agent or CleanupPlanSource.Briefing
            ? CleanupGrouping.Destination(feature, item.Action) != item.DestinationId ? "The destination isn't allowed." : KeptReason(message)
        : message.Suggestion is not { } suggestion || CleanupGrouping.Destination(feature, suggestion) != item.DestinationId
            ? "The suggestion changed since the preview."
        : KeptReason(message);

    private static string? KeptReason(CleanupMessageState message) =>
        message.Kept ? "You chose to keep this sender."
        : message.NearKept ? "Similar to mail you chose to keep."
        : null;

}
