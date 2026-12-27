using System.Text;
using System.Text.RegularExpressions;

namespace TayOs.Components.Panes.Mail;

/// <summary>Display text for mailbox freshness, message times and untrusted provider fields.</summary>
public static partial class MailFormat
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);

    public static string Subject(string? subject) => string.IsNullOrEmpty(subject) ? "(no subject)" : subject;

    /// <summary>Why one-click unsubscribe isn't offered for a group, in plain language.</summary>
    public static string UnsubscribeUnavailable(OneClickUnsubscribeStatus status) => status switch
    {
        OneClickUnsubscribeStatus.NoOneClickHeaders => "the sender doesn't offer one-click unsubscribe.",
        OneClickUnsubscribeStatus.UnsupportedEndpoint => "the sender's unsubscribe address isn't a single public HTTPS address.",
        OneClickUnsubscribeStatus.NotSigned => "the message isn't signed by its sender.",
        OneClickUnsubscribeStatus.HeadersNotSigned => "the sender's signature doesn't cover its unsubscribe request.",
        OneClickUnsubscribeStatus.SignatureInvalid => "the sender's signature didn't verify.",
        OneClickUnsubscribeStatus.KeyLookupFailed => "the sender's signing key couldn't be checked. Try a new preview later.",
        OneClickUnsubscribeStatus.TooLarge => "the message is too large to check.",
        OneClickUnsubscribeStatus.MessageGone => "the message is no longer in the mailbox.",
        _ => "Taylor OS didn't check this sender in this preview."
    };

    /// <summary>An approved unsubscribe's result, for a finished cleanup.</summary>
    public static string UnsubscribeOutcome(CleanupUnsubscribeOutcome? outcome) => outcome switch
    {
        CleanupUnsubscribeOutcome.Succeeded => "succeeded",
        CleanupUnsubscribeOutcome.Skipped => "skipped",
        CleanupUnsubscribeOutcome.Blocked => "blocked",
        CleanupUnsubscribeOutcome.Failed => "failed",
        CleanupUnsubscribeOutcome.Attempting => "unknown",
        _ => "not started"
    };

    public static string Sender(string? sender) => string.IsNullOrEmpty(sender) ? "(unknown sender)" : sender;

    /// <summary>
    /// A sender's display name for compact rows, such as "Riley Chen" from <c>Riley Chen &lt;riley@example.test&gt;</c>,
    /// falling back to the address when there's no name. The reading pane shows the full sender.
    /// </summary>
    public static string SenderName(string? sender)
    {
        var text = sender?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return Sender(null);
        }
        var open = text.LastIndexOf('<');
        if (open < 0 || !text.EndsWith('>'))
        {
            return text;
        }
        var name = DecodeWords(text[..open].Trim()).Trim().Trim('"', '\'').Trim();
        if (name.Length > 0)
        {
            return name;
        }
        var address = text[(open + 1)..^1].Trim();
        return address.Length > 0 ? address : text;
    }

    // RFC 2047 encoded words, such as =?UTF-8?Q?Ren=C3=A9?=, as some providers return raw From headers.
    [GeneratedRegex(@"=\?(?<charset>[^?*\s]+)(\*[^?\s]*)?\?(?<encoding>[BbQq])\?(?<text>[^?\s]*)\?=(\s+(?==\?))?")]
    private static partial Regex EncodedWord();

    private static string DecodeWords(string value) => value.Contains("=?", StringComparison.Ordinal)
        ? EncodedWord().Replace(value, match => DecodeWord(match) ?? match.Value)
        : value;

    private static string? DecodeWord(Match match)
    {
        try
        {
            var encoding = Encoding.GetEncoding(match.Groups["charset"].Value);
            var text = match.Groups["text"].Value;
            if (match.Groups["encoding"].Value is "B" or "b")
            {
                return encoding.GetString(Convert.FromBase64String(text));
            }
            var bytes = new List<byte>(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '_')
                {
                    bytes.Add((byte)' ');
                }
                else if (text[i] == '=' && i + 2 < text.Length && byte.TryParse(text.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var value))
                {
                    bytes.Add(value);
                    i += 2;
                }
                else
                {
                    bytes.Add((byte)text[i]);
                }
            }
            return encoding.GetString(bytes.ToArray());
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return null;
        }
    }

    public static string Freshness(PaneInboxMailbox mailbox, DateTimeOffset now)
    {
        if (mailbox.LastSuccessAtUtc is not { } synced)
        {
            return mailbox.NeverSynced ? "Not synced yet" : "No successful sync yet";
        }
        var age = now - synced;
        var text = age < TimeSpan.FromMinutes(1) ? "just now"
            : age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} min ago"
            : age < TimeSpan.FromDays(1) ? $"{(int)age.TotalHours} h ago"
            : synced.ToLocalTime().ToString("g");
        return age > StaleAfter ? $"Last synced {text} (out of date)" : $"Synced {text}";
    }

    /// <summary>The time for mail received today, otherwise the date.</summary>
    public static string ShortTime(DateTimeOffset receivedAtUtc, DateTimeOffset now)
    {
        var received = receivedAtUtc.ToLocalTime();
        return received.Date == now.ToLocalTime().Date ? received.ToString("t") : received.ToString("MMM d");
    }

    public static string Similarity(double similarity) => $"{Math.Floor(Math.Clamp(similarity, 0, 1) * 100):0}% similar";
}
