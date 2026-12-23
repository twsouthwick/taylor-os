using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Today;

public sealed record TodayPaperEdition(DateTimeOffset PreparedAt, TimeZoneInfo Zone, string? ZoneNotice,
    PaperSection<PaperAppointment> Agenda, PaperSection<PaperMailStory> Mail, PaperSection<PaperNewsStory> News,
    PaperStory? Lead)
{
    public DateOnly Date => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(PreparedAt, Zone).DateTime);

    /// <summary>Copilot's validated editorial choices, or null for the edition built straight from saved sources.</summary>
    public PaperCuration? Curation { get; init; }

    /// <summary>The day's forecast at the owner's default place, shown in the masthead. It is never a story.</summary>
    public PaperSection<DailyWeather> Weather { get; init; } = new([], []);
}

public enum PaperLayout { FrontPage, DeskEdition }

/// <summary>
/// What Copilot chose for a curated edition. The stories themselves stay the saved, attributed sources; only the order,
/// lead, layout and this standfirst come from the model.
/// </summary>
public sealed record PaperCuration(DateTimeOffset CuratedAt, string Standfirst, PaperLayout Layout);

public enum PaperFullTextState { Loaded, Unavailable }

/// <summary>
/// A full email nominated for the edition: the whole available body as plain text, or why it couldn't be loaded.
/// </summary>
public sealed record PaperFullText(PaperFullTextState State, string Text);

public sealed record PaperSection<T>(IReadOnlyList<T> Items, IReadOnlyList<PaperSourceNotice> Notices);

public enum PaperSourceState { Disabled, Missing, Stale, Failed }

public sealed record PaperSourceNotice(PaperSourceState State, string Text);

public sealed record PaperCalendarSource(string AccountAlias, string CalendarId, string CalendarName);
public sealed record PaperAppointment(PaperCalendarSource Source, CalendarEvent Event) : PaperStory;

public abstract record PaperStory;

public sealed record PaperMailFacts(string MailboxAlias, string MailboxName, string MessageId, int ContentVersion,
    string Sender, string Subject, DateTimeOffset ReceivedAt, string? WebLink);

public sealed record PaperMailStory(PaperMailFacts Facts, string? SavedSummary) : PaperStory
{
    /// <summary>The full message Copilot nominated for this story, or null when the edition shows only its summary.</summary>
    public PaperFullText? FullText { get; init; }
}

public sealed record PaperNewsStory(IReadOnlyList<NewsDigestStatement> Statements, IReadOnlyList<NewsDigestSource> Sources,
    bool ConflictingReports) : PaperStory;
