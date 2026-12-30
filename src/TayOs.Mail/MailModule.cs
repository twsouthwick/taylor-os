using TayOs.Accounts;

namespace TayOs.Mail;

public static class MailModule
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds the Inbox: its tables in the <c>mail</c> schema, sync and triage, cleanup, digests, embeddings and the
        /// read API the dashboard panes use.
        /// </summary>
        public ITayOsBuilder AddMail() => builder
            .AddAccountAccessArea(new(MailAccountAccess.ReadId, "Read mail", "Read messages without moving them.")
                { GroupLabel = "Mail", WriteId = MailAccountAccess.WriteId })
            .AddAccountAccessArea(new(MailAccountAccess.WriteId, "Move mail",
                "Read messages and move them between folders, for example during cleanup.")
                { ChoiceLabel = "Read and move", SummaryLabel = "read and move" })
            .AddMailModel()
            .AddMailProtection()
            .AddMailPlatform()
            .AddMailUser()
            .AddMailHtmlToText()
            .AddMailReconnectObserver()
            .AddTodayAccountSource<IInboxChangesFeature>()
            .AddTodayPaperContributor<MailPaperContributor>()
            .AddInboxSync()
            .AddInboxBriefing()
            .AddCleanup()
            .AddAgenticCleanup()
            .AddOneClickUnsubscribeVerification()
            .AddOneClickUnsubscribeSender()
            .AddMailAgentJobs()
            .AddMailAgentTools()
            .AddMailEmbeddings()
            .AddMailJobAdmission()
            .AddMailRetention();
    }
}
