
namespace TayOs.Mail;

/// <summary>One eligible message as read for a new cleanup preview.</summary>
internal sealed record CleanupCandidate(string ProviderMessageId, int ContentVersion, string SenderKey, string Sender, string Subject,
    DateTimeOffset ReceivedAtUtc, MailSuggestion? Suggestion = null, string? FolderId = null, string? FolderName = null);

/// <summary>
/// Builds the rows of a new cleanup preview from messages the store has already read as eligible. It has no database
/// access: <see cref="CleanupPlanStore"/> owns the owner lock, grant and lease checks, eligibility queries and the save.
/// </summary>
internal static class CleanupPlanBuilder
{
    internal static CleanupPlan NewPlan(Guid ownerId, string alias, Guid planId, string provider, Guid grantRevision,
        DateTimeOffset now, SemanticCleanupOptions? semantic, CleanupPlanSource source) => new()
    {
        OwnerId = ownerId, Id = planId, MailboxAlias = alias, Provider = provider, GrantRevision = grantRevision, Source = source,
        Status = CleanupPlanStatus.Prepared, CreatedAtUtc = now, ExpiresAtUtc = now + CleanupPlanStore.PreviewLifetime,
        SemanticModel = semantic?.Model, SimilarityThreshold = semantic?.Threshold
    };

    /// <summary>
    /// Adds each candidate with its classifier suggestion, grouped by sender, normalized subject and destination. A
    /// suggestion without an allowlisted destination on the plan's provider is left out.
    /// </summary>
    internal static void AddSuggestions(CleanupPlan plan, MailCleanupFeature feature, IEnumerable<CleanupCandidate> candidates)
    {
        foreach (var message in candidates)
        {
            if (message.Suggestion is not { } action || CleanupGrouping.Destination(feature, action) is not { } destination)
            {
                continue;
            }
            plan.Items.Add(Item(plan, message, action, destination,
                CleanupGrouping.GroupKey(message.SenderKey, CleanupGrouping.NormalizeSubject(message.Subject), destination,
                    message.FolderId), null));
        }
    }

    /// <summary>
    /// Adds an agent's or briefing's selected groups and returns how many named messages were dropped. Only messages in
    /// <paramref name="eligible"/> are added, each at most once and at most <see cref="CleanupPlanStore.MaxItems"/> in
    /// all, and only for actions with an allowlisted destination. With <paramref name="versions"/>, a message is added
    /// only while its content version still matches the one that was selected.
    /// </summary>
    internal static int AddSelected(CleanupPlan plan, MailCleanupFeature feature, IReadOnlyList<CleanupProposalGroup> groups,
        IReadOnlyDictionary<string, CleanupCandidate> eligible, IReadOnlyDictionary<string, int>? versions)
    {
        var remaining = new Dictionary<string, CleanupCandidate>(eligible, StringComparer.Ordinal);
        var named = 0;
        var before = plan.Items.Count;
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            var destination = CleanupGrouping.Destination(feature, group.Action);
            var reason = InboxText.Clean(group.Reason, CleanupPlanStore.MaxReasonLength);
            foreach (var id in group.MessageIds)
            {
                named++;
                if (destination is null || plan.Items.Count >= CleanupPlanStore.MaxItems || !remaining.Remove(id, out var message)
                    || versions is not null && versions[id] != message.ContentVersion)
                {
                    continue;
                }
                var groupKey = CleanupGrouping.GroupKey($"agent:{plan.Id:N}",
                    index.ToString(System.Globalization.CultureInfo.InvariantCulture), destination, message.FolderId);
                plan.Items.Add(Item(plan, message, group.Action, destination, groupKey, reason.Length == 0 ? null : reason));
            }
        }
        return named - (plan.Items.Count - before);
    }

    private static CleanupPlanItem Item(CleanupPlan plan, CleanupCandidate message, MailSuggestion action, string destination,
        string groupKey, string? reason) => new()
    {
        OwnerId = plan.OwnerId, PlanId = plan.Id, ProviderMessageId = message.ProviderMessageId,
        ContentVersion = message.ContentVersion, Action = action, DestinationId = destination, GroupKey = groupKey,
        SourceFolderId = message.FolderId, SourceFolderName = message.FolderName,
        SenderKey = message.SenderKey, Sender = message.Sender, Subject = message.Subject, ReceivedAtUtc = message.ReceivedAtUtc,
        Reason = reason
    };
}
