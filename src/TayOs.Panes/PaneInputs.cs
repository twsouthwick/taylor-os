namespace TayOs.Components.Panes;

public interface IPaneFailures
{
    bool IsTransient(Exception exception);
    bool IsSavedDataUnavailable(Exception exception);
}

public sealed record AccountProvider(string Label, string ConnectAction, string? ConnectMailOnlyAction = null);
public sealed record PaneAccount(string DisplayName, string ProviderLabel, string? ReconnectAction, string RemoveAction,
    string? EnableCleanupAction = null, bool CleanupEnabled = false, bool CalendarEnabled = false,
    string? EnableCalendarAction = null, string? ReconnectMailOnlyAction = null);

public interface IAccountsPaneSource
{
    IReadOnlyList<AccountProvider> EnabledProviders { get; }
    Task<PaneAccount[]> ListAsync(Guid ownerId, CancellationToken ct);
}

/// <summary>What Copilot mail jobs send for inference, shown wherever the user can start them.</summary>
public static class CopilotDisclosure
{
    public const string MailData = "Classify and Summarize send GitHub Copilot, under this Taylor OS server's GitHub account, the sender's domain and "
        + "up to 200 characters of the subject and 1,000 of the synced preview for up to 20 unhandled messages, only the "
        + "message you select, or up to 20 of the latest synced Inbox messages in its thread. Sender names and addresses, "
        + "recipients, attachments and message IDs are never sent. Copilot can't use tools or change your mailbox, and its "
        + "summaries and recommendations are only suggestions.";

    public const string MessagesDigest = "Refresh digest sends GitHub Copilot, under this Taylor OS server's GitHub account, up to 200 "
        + "characters of the subject and up to 1,000 characters of each of the latest 3 synced previews and their times for "
        + "each new or changed conversation active in the last 7 days (up to 100 conversations), plus the saved summaries of unchanged "
        + "ones so it can group them. Sender names and addresses, recipients, attachments and message or thread IDs are "
        + "never sent. Copilot can't use tools or change your mailbox. The same request suggests action items, which "
        + "are only suggestions.";

    public const string InboxBriefing = "Refresh briefing sends GitHub Copilot, under this Taylor OS server's GitHub account, up to 200 "
        + "characters of the subject and 700 of the synced preview for up to 40 messages in this Inbox, plus their Taylor OS sections "
        + "and groupings. It does not send provider message IDs, sender fields, attachments or full message bodies. Copilot can't "
        + "use tools or change your mailbox.";

    public const string CleanupChat = "Ask Copilot sends GitHub Copilot, under this Taylor OS server's GitHub account, your request, "
        + "your earlier requests in this chat and your saved cleanup instructions. While it works, Copilot can use only three "
        + "read-only Taylor OS tools to look up mail in this mailbox that needs nothing from you: the sender's address, up to 200 "
        + "characters of the subject and of the synced preview, and the received date. Sender names, recipients, attachments, "
        + "full message bodies and message IDs are never sent. Copilot can only propose a cleanup preview; nothing moves until you "
        + "review and confirm it.";
}

public sealed record MailboxSelection(string Alias, string Status);

public interface IMailboxSelection
{
    Task<MailboxSelection?> LoadAsync(CancellationToken ct);
    Task<MailboxSelection> SelectAsync(string alias, DateTimeOffset selectedAtUtc, CancellationToken ct);
}
