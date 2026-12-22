using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TayOs.Mail;

/// <summary>Grouping keys, destinations and the confirmation digest for cleanup previews.</summary>
internal static partial class CleanupGrouping
{
    // Outlook well-known folders. A move never targets anything else.
    internal const string OutlookArchive = OutlookCleanupDestination.Archive;
    internal const string OutlookDeletedItems = OutlookCleanupDestination.DeletedItems;

    // Gmail label changes: archive removes the INBOX label, delete moves the message to Trash.
    internal const string GmailArchive = GmailCleanupDestination.Archive;
    internal const string GmailTrash = GmailCleanupDestination.Trash;

    /// <summary>The provider destination for a suggestion, or null when the provider or suggestion can't be cleaned up.</summary>
    internal static string? Destination(string provider, MailSuggestion suggestion) => (provider, suggestion) switch
    {
        (ConnectedAccountProviders.Graph, MailSuggestion.Archive) => OutlookArchive,
        (ConnectedAccountProviders.Graph, MailSuggestion.Delete) => OutlookDeletedItems,
        (ConnectedAccountProviders.Google, MailSuggestion.Archive) => GmailArchive,
        (ConnectedAccountProviders.Google, MailSuggestion.Delete) => GmailTrash,
        _ => null
    };

    internal static string DestinationLabel(string destinationId) => CleanupDestinations.Label(destinationId);

    /// <summary>The sender's lowercased address: the last "&lt;address&gt;" if present, otherwise the whole sender.</summary>
    internal static string SenderKey(string? sender)
    {
        if (string.IsNullOrWhiteSpace(sender))
        {
            return "";
        }
        var match = AngleAddress().Match(sender);
        var key = (match.Success ? match.Groups[1].Value : sender).Trim().ToLowerInvariant();
        return key.Length > 256 ? key[..256] : key;
    }

    /// <summary>
    /// The subject without reply and forward prefixes, with digit runs folded, so recurring mail such as
    /// "Your order #1234 shipped" groups together.
    /// </summary>
    internal static string NormalizeSubject(string? subject)
    {
        var value = (subject ?? "").Trim();
        string previous;
        do
        {
            previous = value;
            value = ReplyPrefix().Replace(value, "").Trim();
        }
        while (value != previous);
        value = Digits().Replace(value.ToLowerInvariant(), "#");
        value = Whitespace().Replace(value, " ").Trim();
        return value.Length > 128 ? value[..128] : value;
    }

    internal static string GroupKey(string senderKey, string normalizedSubject, string destinationId, string? sourceFolderId = null) =>
        Hash($"{senderKey}\n{normalizedSubject}\n{destinationId}" + (sourceFolderId is null ? "" : $"\n{sourceFolderId}"))[..32];

    /// <summary>Hashes the exact plan the owner reviews: its identity, grant revision and included items.</summary>
    internal static string Digest(Guid planId, Guid grantRevision, IEnumerable<CleanupPlanItem> items)
    {
        var builder = new StringBuilder();
        builder.Append(planId.ToString("N")).Append('\n').Append(grantRevision.ToString("N"));
        foreach (var item in items.Where(i => !i.Excluded).OrderBy(i => i.ProviderMessageId, StringComparer.Ordinal))
        {
            builder.Append('\n').Append(item.ProviderMessageId).Append('\t')
                .Append(item.ContentVersion.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(item.DestinationId);
            if (item.SourceFolderId is { } folder)
            {
                builder.Append("\tfolder\t").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(folder)));
            }
            if (item.UnsubscribeSelected)
            {
                // Binds the approval to the exact verified endpoint and signer the owner saw.
                builder.Append("\tunsubscribe\t").Append(item.UnsubscribeEndpointProtected).Append('\t').Append(item.UnsubscribeDomain);
            }
        }
        return Hash(builder.ToString());
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Cosine similarity of two same-sized vectors, or null when they can't be compared.</summary>
    internal static double? CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length == 0 || a.Length != b.Length)
        {
            return null;
        }
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * (double)b[i];
            normA += a[i] * (double)a[i];
            normB += b[i] * (double)b[i];
        }
        return normA == 0 || normB == 0 ? null : dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
    }

    /// <summary>
    /// Joins exact-pattern groups whose mail is similar in meaning. Larger groups anchor first; a group joins the first
    /// anchor with the same destination where any of its vectors is at least <paramref name="threshold"/> similar to one
    /// of the anchor's own items, so matches never chain through another joined group. Joined items take the anchor's
    /// group key and record that similarity. Items without a vector keep their exact group.
    /// </summary>
    internal static void JoinSimilarGroups(IReadOnlyList<CleanupPlanItem> items, IReadOnlyDictionary<string, float[]> vectors,
        double threshold)
    {
        var groups = items.GroupBy(i => i.GroupKey, StringComparer.Ordinal)
            .Select(g => g.ToList())
            .OrderByDescending(g => g.Count).ThenBy(g => g[0].GroupKey, StringComparer.Ordinal)
            .ToList();
        List<List<CleanupPlanItem>> anchors = [];
        foreach (var group in groups)
        {
            var joined = false;
            foreach (var anchor in anchors.Where(a => a[0].DestinationId == group[0].DestinationId
                && a[0].SourceFolderId == group[0].SourceFolderId))
            {
                if (BestSimilarity(group, anchor, vectors) is { } similarity && similarity >= threshold)
                {
                    foreach (var item in group)
                    {
                        item.GroupKey = anchor[0].GroupKey;
                        item.Similarity = Math.Round(similarity, 4);
                    }
                    joined = true;
                    break;
                }
            }
            if (!joined)
            {
                anchors.Add(group);
            }
        }
    }

    private static double? BestSimilarity(List<CleanupPlanItem> group, List<CleanupPlanItem> anchor, IReadOnlyDictionary<string, float[]> vectors)
    {
        double? best = null;
        foreach (var item in group)
        {
            if (!vectors.TryGetValue(item.ProviderMessageId, out var vector))
            {
                continue;
            }
            foreach (var other in anchor)
            {
                if (vectors.TryGetValue(other.ProviderMessageId, out var otherVector)
                    && CosineSimilarity(vector, otherVector) is { } similarity && (best is null || similarity > best))
                {
                    best = similarity;
                }
            }
        }
        return best;
    }

    /// <summary>
    /// The item a group is named after: its newest exact-pattern item, or its newest item when only mail that joined by
    /// meaning remains.
    /// </summary>
    internal static CleanupPlanItem Anchor(IEnumerable<CleanupPlanItem> items) =>
        items.OrderBy(i => i.Similarity is not null).ThenByDescending(i => i.ReceivedAtUtc)
            .ThenBy(i => i.ProviderMessageId, StringComparer.Ordinal).First();

    /// <summary>Why a group's items matched. Mentions no message content, so it's safe to show beside untrusted text.</summary>
    internal static string MatchReason(int exact, int similar, double? minSimilarity)
    {
        var percent = $"at least {Math.Floor((minSimilarity ?? 0) * 100):0}% similar";
        return similar == 0 ? "Same sender, subject pattern and destination."
            : exact == 0 ? $"Similar in meaning to mail grouped here ({percent})."
            : $"{exact} {(exact == 1 ? "shares" : "share")} the sender and subject pattern; {similar} more "
              + $"{(similar == 1 ? "is" : "are")} similar in meaning ({percent}).";
    }

    /// <summary>Why an agent plan's group was proposed. The reason is model output, so it's labelled as such.</summary>
    internal static string AgentReason(string? reason) =>
        string.IsNullOrEmpty(reason) ? "Proposed by Copilot from your instructions." : $"Proposed by Copilot: {reason}";

    [GeneratedRegex(@"<([^<>]*)>\s*$")]
    private static partial Regex AngleAddress();

    [GeneratedRegex(@"^((re|fw|fwd|aw|sv|wg)(\[\d+\])?\s*:\s*)", RegexOptions.IgnoreCase)]
    private static partial Regex ReplyPrefix();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
