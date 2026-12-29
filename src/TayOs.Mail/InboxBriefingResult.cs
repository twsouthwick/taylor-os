namespace TayOs.Mail;

internal static class InboxBriefingResult
{
    private const string Section = "mail.inboxBriefing";

    internal static JobResult WithInboxBriefing(this JobResult result, InboxBriefing briefing) =>
        result.WithSection(Section, briefing);

    internal static InboxBriefing? GetInboxBriefing(this JobResult result) =>
        result.GetSection<InboxBriefing>(Section);
}
