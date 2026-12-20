using TayOs.Models;

namespace TayOs.Mail;

/// <summary>The well-known mail job kinds and change topic. Their names are stored, so they never change.</summary>
public static class MailJobKinds
{
    private static readonly JobKind SyncInboxKind = new("SyncInbox");
    private static readonly JobKind EmbedMessagesKind = new("EmbedMessages");
    private static readonly JobKind ClassifyMessagesKind = new("ClassifyMessages");
    private static readonly JobKind BuildCleanupPreviewKind = new("BuildCleanupPreview");
    private static readonly JobKind ApplyCleanupPlanKind = new("ApplyCleanupPlan");
    private static readonly JobKind SummarizeMessagesKind = new("SummarizeMessages");
    private static readonly JobKind DigestMessagesKind = new("DigestMessages");
    private static readonly JobKind AgenticCleanupTurnKind = new("AgenticCleanupTurn");
    private static readonly JobKind DigestInboxBriefingKind = new("DigestInboxBriefing");
    private static readonly JobKind PrepareBriefingCleanupKind = new("PrepareBriefingCleanup");
    private static readonly JobKind TriageInboxKind = new("TriageInbox");

    extension(JobKind)
    {
        public static JobKind SyncInbox => SyncInboxKind;
        public static JobKind EmbedMessages => EmbedMessagesKind;
        public static JobKind ClassifyMessages => ClassifyMessagesKind;
        public static JobKind BuildCleanupPreview => BuildCleanupPreviewKind;
        public static JobKind ApplyCleanupPlan => ApplyCleanupPlanKind;
        public static JobKind SummarizeMessages => SummarizeMessagesKind;
        public static JobKind DigestMessages => DigestMessagesKind;
        public static JobKind AgenticCleanupTurn => AgenticCleanupTurnKind;
        public static JobKind DigestInboxBriefing => DigestInboxBriefingKind;
        public static JobKind PrepareBriefingCleanup => PrepareBriefingCleanupKind;
        public static JobKind TriageInbox => TriageInboxKind;
    }

    extension(ChangeTopic)
    {
        /// <summary>Synced Inbox changes, optionally for one connection.</summary>
        public static ChangeTopic Inbox(string? alias = null) => new("inbox", alias);
    }
}
