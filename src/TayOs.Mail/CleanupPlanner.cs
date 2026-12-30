namespace TayOs.Mail;

/// <summary>
/// Decides what a new cleanup preview proposes from mail the store has already read as eligible. It has no database
/// access and authorizes nothing: <see cref="CleanupPlanStore"/> owns the owner lock, the grant, move access and lease
/// checks, and rechecks every row of the draft before it saves.
/// </summary>
internal static class CleanupPlanner
{
    internal const int MaxItems = 200;
    internal const int MaxReasonLength = 200;

    /// <summary>
    /// Plans the classifier's suggestions, grouped by sender, normalized subject, destination and folder. A suggestion
    /// without an allowlisted destination is left out, and only the oldest <see cref="MaxItems"/> are read. With
    /// <paramref name="semantic"/>, exact-pattern groups that are similar in meaning are joined.
    /// </summary>
    internal static CleanupDraft Preview(CleanupCandidates candidates, SemanticCleanupOptions? semantic)
    {
        List<CleanupPlanItem> items = [];
        foreach (var message in candidates.Messages)
        {
            if (message.Suggestion is not { } action || CleanupGrouping.Destination(candidates.Cleanup, action) is not { } destination)
            {
                continue;
            }
            items.Add(Item(message, action, destination,
                CleanupGrouping.GroupKey(message.SenderKey, CleanupGrouping.NormalizeSubject(message.Subject), destination,
                    message.FolderId), null));
        }
        if (semantic is not null && items.Count > 1 && candidates.Vectors is { Count: > 0 } vectors)
        {
            CleanupGrouping.JoinSimilarGroups(items, vectors, semantic.Threshold);
        }
        return new(CleanupPlanSource.Suggestions, items.Select(Draft).ToList(),
            Omitted: Math.Max(0, candidates.Total - candidates.Messages.Count));
    }

    /// <summary>
    /// Plans an agent's or briefing's selected groups. Only messages in <paramref name="eligible"/> are added, each at most
    /// once and at most <see cref="MaxItems"/> in all, and only for actions with an allowlisted destination; the rest are
    /// counted as dropped. With <paramref name="versions"/>, a message is added only while its content version still
    /// matches the one that was selected.
    /// </summary>
    internal static CleanupDraft Proposal(Guid planId, CleanupPlanSource source, CleanupCandidates eligible,
        IReadOnlyList<CleanupProposalGroup> groups, IReadOnlyDictionary<string, int>? versions = null)
    {
        var remaining = eligible.Messages.ToDictionary(m => m.MessageId, StringComparer.Ordinal);
        List<CleanupDraftItem> items = [];
        var named = 0;
        for (var index = 0; index < groups.Count; index++)
        {
            var group = groups[index];
            var destination = CleanupGrouping.Destination(eligible.Cleanup, group.Action);
            var reason = InboxText.Clean(group.Reason, MaxReasonLength);
            foreach (var id in group.MessageIds)
            {
                named++;
                if (destination is null || items.Count >= MaxItems || !remaining.Remove(id, out var message)
                    || versions is not null && (!versions.TryGetValue(id, out var version) || version != message.ContentVersion))
                {
                    continue;
                }
                var groupKey = CleanupGrouping.GroupKey($"agent:{planId:N}",
                    index.ToString(System.Globalization.CultureInfo.InvariantCulture), destination, message.FolderId);
                items.Add(new(message.MessageId, message.ContentVersion, group.Action, destination, groupKey, message.FolderId,
                    reason.Length == 0 ? null : reason));
            }
        }
        return new(source, items, Dropped: named - items.Count);
    }

    private static CleanupPlanItem Item(CleanupCandidate message, MailSuggestion action, string destination, string groupKey,
        string? reason) => new()
    {
        ProviderMessageId = message.MessageId, ContentVersion = message.ContentVersion, Action = action,
        DestinationId = destination, GroupKey = groupKey, SourceFolderId = message.FolderId, Reason = reason
    };

    private static CleanupDraftItem Draft(CleanupPlanItem item) => new(item.ProviderMessageId, item.ContentVersion, item.Action,
        item.DestinationId, item.GroupKey, item.SourceFolderId, item.Reason, item.Similarity);
}
