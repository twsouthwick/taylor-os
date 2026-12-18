using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TayOs.Data;

namespace TayOs.Services;

/// <summary>Grouping keys, destinations and the confirmation digest for cleanup previews.</summary>
internal static partial class CleanupGrouping
{
    // Outlook well-known folders. A move never targets anything else.
    internal const string OutlookArchive = "archive";
    internal const string OutlookDeletedItems = "deleteditems";

    // Gmail label changes: archive removes the INBOX label, delete moves the message to Trash.
    internal const string GmailArchive = "remove-label:INBOX";
    internal const string GmailTrash = "TRASH";

    /// <summary>The provider destination for a suggestion, or null when the provider or suggestion can't be cleaned up.</summary>
    internal static string? Destination(string provider, MailSuggestion suggestion) => (provider, suggestion) switch
    {
        (ConnectedAccountProviders.Graph, MailSuggestion.Archive) => OutlookArchive,
        (ConnectedAccountProviders.Graph, MailSuggestion.Delete) => OutlookDeletedItems,
        (ConnectedAccountProviders.Google, MailSuggestion.Archive) => GmailArchive,
        (ConnectedAccountProviders.Google, MailSuggestion.Delete) => GmailTrash,
        _ => null
    };

    internal static string DestinationLabel(string destinationId) => destinationId switch
    {
        OutlookArchive => "Move to Archive",
        OutlookDeletedItems => "Move to Deleted Items",
        GmailArchive => "Archive (remove Inbox label)",
        GmailTrash => "Move to Trash",
        _ => "Unknown destination"
    };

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

    internal static string GroupKey(string senderKey, string normalizedSubject, string destinationId) =>
        Hash($"{senderKey}\n{normalizedSubject}\n{destinationId}")[..32];

    /// <summary>Hashes the exact plan the owner reviews: its identity, grant revision and included items.</summary>
    internal static string Digest(Guid planId, Guid grantRevision, IEnumerable<CleanupPlanItem> items)
    {
        var builder = new StringBuilder();
        builder.Append(planId.ToString("N")).Append('\n').Append(grantRevision.ToString("N"));
        foreach (var item in items.Where(i => !i.Excluded).OrderBy(i => i.ProviderMessageId, StringComparer.Ordinal))
        {
            builder.Append('\n').Append(item.ProviderMessageId).Append('\t')
                .Append(item.ContentVersion.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(item.DestinationId);
        }
        return Hash(builder.ToString());
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    [GeneratedRegex(@"<([^<>]*)>\s*$")]
    private static partial Regex AngleAddress();

    [GeneratedRegex(@"^((re|fw|fwd|aw|sv|wg)(\[\d+\])?\s*:\s*)", RegexOptions.IgnoreCase)]
    private static partial Regex ReplyPrefix();

    [GeneratedRegex(@"\d+")]
    private static partial Regex Digits();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
