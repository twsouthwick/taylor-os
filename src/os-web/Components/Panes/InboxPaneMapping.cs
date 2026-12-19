using TayOs.Data;
using TayOs.Services;

namespace TayOs.Components.Panes;

internal static class InboxPaneMapping
{
    internal static PaneInboxMailbox ToPaneMailbox(InboxMailboxView mailbox) =>
        new(mailbox.Alias, mailbox.DisplayName, ConnectedAccountSettings.Label(mailbox.Provider),
            mailbox.LastSuccessAtUtc, mailbox.LastError, mailbox.Status == InboxSyncStatus.NeverSynced,
            mailbox.Status is InboxSyncStatus.Failed or InboxSyncStatus.Reconnect or InboxSyncStatus.Cancelled, mailbox.CleanupEnabled);

    internal static PaneInboxPage ToPanePage(InboxGroupPage page, PaneInboxGroup group) =>
        new(group, page.Total, page.Messages.Select(message => new PaneInboxMessage(message.MailboxAlias, message.MessageId,
            message.Sender, message.Subject, message.ReceivedAtUtc, message.IsRead, message.HandledAtUtc,
            message.Rationale, message.StatusLabel, message.ThreadCount, message.LeftAloneReason)
            { ContentVersion = message.ContentVersion }).ToArray());
}
