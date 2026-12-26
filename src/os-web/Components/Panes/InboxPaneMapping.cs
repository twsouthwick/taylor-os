using TayOs.Data;
using TayOs.Services;

namespace TayOs.Components.Panes;

internal static class InboxPaneMapping
{
    internal static async Task<PaneInboxMailbox[]> ToPaneMailboxesAsync(IReadOnlyList<InboxMailboxView> mailboxes,
        ConnectedAccountSettings accounts, IConnectedAccountAccessGaps gaps, CancellationToken ct)
    {
        var grantable = mailboxes.Any(mailbox => !mailbox.CanReadMail)
            ? (await gaps.ReadMissingAsync(ConnectedAccountAccess.MailRead, ct)).Select(gap => gap.Alias).ToHashSet(StringComparer.Ordinal)
            : null;
        return ToPaneMailboxes(mailboxes, accounts, grantable);
    }

    internal static PaneInboxMailbox[] ToPaneMailboxes(IEnumerable<InboxMailboxView> mailboxes, ConnectedAccountSettings accounts,
        IReadOnlySet<string>? grantable = null) =>
        mailboxes.Where(mailbox => mailbox.CanReadMail || grantable?.Contains(mailbox.Alias) == true)
            .Select(mailbox => ToPaneMailbox(mailbox, accounts)).ToArray();

    private static PaneInboxMailbox ToPaneMailbox(InboxMailboxView mailbox, ConnectedAccountSettings accounts) =>
        new(mailbox.Alias, mailbox.DisplayName, accounts.Label(mailbox.Provider),
            mailbox.LastSuccessAtUtc, mailbox.LastError, mailbox.Status == InboxSyncStatus.NeverSynced,
            mailbox.Status is InboxSyncStatus.Failed or InboxSyncStatus.Reconnect or InboxSyncStatus.Cancelled, mailbox.CanMoveMail)
            { CanReadMail = mailbox.CanReadMail };

    internal static PaneInboxPage ToPanePage(InboxGroupPage page, PaneInboxGroup group) =>
        new(group, page.Total, page.Messages.Select(ToPaneMessage).ToArray());

    internal static PaneInboxMessage ToPaneMessage(InboxMessageView message) =>
        new(message.MailboxAlias, message.MessageId, message.Sender, message.Subject, message.ReceivedAtUtc, message.IsRead,
            message.HandledAtUtc, message.Rationale, message.StatusLabel, message.ThreadCount, message.LeftAloneReason)
        { ContentVersion = message.ContentVersion, FolderName = message.FolderName };
}
