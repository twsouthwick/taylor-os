using TayOs.Services;

namespace TayOs.Mail;

/// <summary>The user's synced mail and the stores the Mail module adds to the user. Read it with <c>user.Mail</c>.</summary>
public interface IUserMail
{
    IMailInbox Inbox { get; }
    IMailContentSource Content { get; }
    IMailClassificationStore Classifications { get; }
    IMessageThreadSource Threads { get; }
    IInboxBriefings Briefings { get; }
    ISavedTodayInbox SavedToday { get; }
    IInboxTriage Triage { get; }
    IMailFolderSelection FolderSelection { get; }
    IMailFolderBrowsing Folders { get; }
    ICleanupPlans CleanupPlans { get; }
    ICleanupInstructions CleanupInstructions { get; }
    IMailboxOperationStore Operations { get; }
    IMailboxSelectionStore Selection { get; }
    IMessageSimilarity Similarity { get; }
    IMessageDigests Digests { get; }
}

public static class MailUserExtensions
{
    extension(ITayOsUser user)
    {
        public IUserMail Mail => user.Features.Get<IUserMail>()
            ?? throw new InvalidOperationException("Mail isn't available for this user.");
    }
}
