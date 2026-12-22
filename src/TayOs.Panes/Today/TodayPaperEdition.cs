using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

public sealed record TodayPaperEdition(DateTimeOffset PreparedAt, TimeZoneInfo Zone, string? ZoneNotice,
    PaperSection<PaperAppointment> Agenda, PaperSection<PaperMailStory> Mail, PaperSection<PaperNewsStory> News,
    PaperStory? Lead)
{
    public DateOnly Date => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(PreparedAt, Zone).DateTime);
}

public sealed record PaperSection<T>(IReadOnlyList<T> Items, IReadOnlyList<PaperSourceNotice> Notices);

public enum PaperSourceState { Disabled, Missing, Stale, Failed }

public sealed record PaperSourceNotice(PaperSourceState State, string Text);

public sealed record PaperCalendarSource(string AccountAlias, string CalendarId, string CalendarName);
public sealed record PaperAppointment(PaperCalendarSource Source, CalendarEvent Event) : PaperStory;

public abstract record PaperStory;

public sealed record PaperMailFacts(string MailboxAlias, string MailboxName, string MessageId, int ContentVersion,
    string Sender, string Subject, DateTimeOffset ReceivedAt, string? WebLink);

public sealed record PaperMailStory(PaperMailFacts Facts, string? SavedSummary) : PaperStory;

public sealed record PaperNewsStory(IReadOnlyList<NewsDigestStatement> Statements, IReadOnlyList<NewsDigestSource> Sources,
    bool ConflictingReports) : PaperStory;
