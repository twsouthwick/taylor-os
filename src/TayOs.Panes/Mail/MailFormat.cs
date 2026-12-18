namespace TayOs.Components.Panes.Mail;

/// <summary>Display text for mailbox freshness, message times and untrusted provider fields.</summary>
public static class MailFormat
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);

    public static string Subject(string? subject) => string.IsNullOrEmpty(subject) ? "(no subject)" : subject;

    public static string Sender(string? sender) => string.IsNullOrEmpty(sender) ? "(unknown sender)" : sender;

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
