namespace TayOs.Mail;

internal static class InboxBriefingResult
{
    private const string Section = "mail.inboxBriefing";
    private const string LegacySection = "InboxBriefing";

    internal static JobResult WithInboxBriefing(this JobResult result, InboxBriefing briefing)
    {
        var updated = result.WithSection(Section, briefing);
        updated.Sections!.Remove(LegacySection);
        return updated;
    }

    internal static InboxBriefing? GetInboxBriefing(this JobResult result) =>
        result.GetSection<InboxBriefing>(Section) ?? result.GetSection<InboxBriefing>(LegacySection);
}
