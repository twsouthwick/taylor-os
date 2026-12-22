using TayOs.Models;

namespace TayOs.Mail;

/// <summary>The well-known mail job kinds. Their names are stored, so they never change.</summary>
public static class MailJobKinds
{
    public static JobKind SyncInbox { get; } = new("SyncInbox");
    public static JobKind EmbedMessages { get; } = new("EmbedMessages");
    public static JobKind ClassifyMessages { get; } = new("ClassifyMessages");
    public static JobKind BuildCleanupPreview { get; } = new("BuildCleanupPreview");
    public static JobKind ApplyCleanupPlan { get; } = new("ApplyCleanupPlan");
    public static JobKind SummarizeMessages { get; } = new("SummarizeMessages");
    public static JobKind DigestMessages { get; } = new("DigestMessages");
    public static JobKind AgenticCleanupTurn { get; } = new("AgenticCleanupTurn");
    public static JobKind DigestInboxBriefing { get; } = new("DigestInboxBriefing");
    public static JobKind PrepareBriefingCleanup { get; } = new("PrepareBriefingCleanup");
    public static JobKind TriageInbox { get; } = new("TriageInbox");
}

public static class MailChangeTopics
{
    /// <summary>Synced Inbox changes, optionally for one connection.</summary>
    public static ChangeTopic Inbox(string? alias = null) => new("inbox", alias);

    /// <summary>Synced folders beyond the Inbox, and their selection, optionally for one connection.</summary>
    public static ChangeTopic Folders(string? alias = null) => new("mail-folders", alias);
}
