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
