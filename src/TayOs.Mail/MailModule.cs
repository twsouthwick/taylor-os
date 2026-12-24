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
            .AddMailAccounts()
            .AddMailHtmlToText()
            .AddMailReconnectObserver()
            .AddInboxStore()
            .AddTodayPaperContributor<MailPaperContributor>()
            .AddInboxSync()
            .AddMailFolders()
            .AddSentMailAndBodies()
            .AddInboxBriefing()
            .AddCleanup()
            .AddCleanupInstructions()
            .AddAgenticCleanup()
            .AddOneClickUnsubscribeVerification()
            .AddOneClickUnsubscribeSender()
            .AddMailAgentJobs()
            .AddMailAgentTools()
            .AddMessageDigests()
            .AddMailEmbeddings()
            .AddMailboxOperations()
            .AddMailboxSelection()
            .AddMailJobAdmission()
            .AddMailRetention();
    }
}
