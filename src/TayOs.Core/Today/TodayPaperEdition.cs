using System.Text.Json.Serialization;
using TayOs.Services;
using TayOs.Services.Weather;

namespace TayOs.Today;

public sealed record TodayPaperEdition(DateTimeOffset PreparedAt, TimeZoneInfo Zone, string? ZoneNotice,
    PaperSection<PaperAppointment> Agenda, PaperSection<PaperCorrespondence> Correspondence, PaperSection<PaperReport> Reports,
    PaperStory? Lead)
{
    public DateOnly Date => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(PreparedAt, Zone).DateTime);

    /// <summary>Copilot's validated editorial choices, or null for the edition built straight from saved sources.</summary>
    public PaperCuration? Curation { get; init; }

    /// <summary>The day's forecast at the owner's default place, shown in the masthead. It is never a story.</summary>
    public PaperSection<DailyWeather> Weather { get; init; } = new([], []);

    /// <summary>Registered sections in editorial order, including sections supplied by plugins.</summary>
    public IReadOnlyList<PaperEditionSection> Sections { get; init; } = [];

    public static TodayPaperEdition FromSections(DateTimeOffset preparedAt, TimeZoneInfo zone, string? zoneNotice,
        IReadOnlyList<PaperEditionSection> sections, PaperStory? lead) =>
        new(preparedAt, zone, zoneNotice,
            Project<PaperAppointment>(sections, PaperSectionPresentation.Schedule),
            Project<PaperCorrespondence>(sections, PaperSectionPresentation.Correspondence),
            Project<PaperReport>(sections, PaperSectionPresentation.Reports), lead)
        {
            Sections = sections,
        };

    private static PaperSection<T> Project<T>(IReadOnlyList<PaperEditionSection> sections,
        PaperSectionPresentation presentation) where T : PaperStory
    {
        var matching = sections.Where(section => section.Descriptor.Presentation == presentation).ToArray();
        return matching.Length == 0
            ? new([], [PaperSourceNotice.DisabledSection])
            : new(matching.SelectMany(section => section.Content.Items).OfType<T>().ToArray(),
                matching.SelectMany(section => section.Content.Notices).ToArray());
    }
}

public enum PaperSectionPresentation { Articles, Schedule, Correspondence, Reports }

public sealed record PaperSectionDescriptor(string Id, string Label, int Order,
    PaperSectionPresentation Presentation = PaperSectionPresentation.Articles, bool KeepAll = false,
    PaperSectionDisplay? Display = null);

public sealed record PaperSectionDisplay(string Heading, string Kicker, string LeadLabel,
    string Empty, string? Unselected = null, string? PaneId = null, string? LinkLabel = null);

public sealed record PaperEditionSection(PaperSectionDescriptor Descriptor, PaperSection<PaperStory> Content);

public enum PaperLayout { FrontPage, DeskEdition }

/// <summary>
/// What Copilot chose for a curated edition. The stories themselves stay the saved, attributed sources; only the order,
/// lead, layout and this standfirst come from the model.
/// </summary>
public sealed record PaperCuration(DateTimeOffset CuratedAt, string Standfirst, PaperLayout Layout);

public enum PaperFullTextState { Loaded, Unavailable }

/// <summary>
/// The available full text of a nominated story, or why it couldn't be loaded.
/// </summary>
public sealed record PaperFullText(PaperFullTextState State, string Text);

public sealed record PaperSection<T>(IReadOnlyList<T> Items, IReadOnlyList<PaperSourceNotice> Notices)
{
    /// <summary>Matching items beyond the contributor's edition limit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MoreCount { get; init; }
}

public enum PaperSourceState { Disabled, Missing, Stale, Failed }

public sealed record PaperSourceNotice(PaperSourceState State, string Text)
{
    public static PaperSourceNotice DisabledSection { get; } = new(PaperSourceState.Disabled, "This section is disabled.");
}

public sealed record PaperCalendarSource(string AccountAlias, string CalendarId, string CalendarName);
public sealed record PaperAppointment(PaperCalendarSource Source, CalendarEvent Event) : PaperStory;

[JsonDerivedType(typeof(PaperAppointment), "appointment")]
[JsonDerivedType(typeof(PaperCorrespondence), "correspondence")]
[JsonDerivedType(typeof(PaperReport), "report")]
[JsonDerivedType(typeof(PaperArticle), "article")]
public abstract record PaperStory;

public sealed record PaperArticle(string Title, string Text, string? Url = null) : PaperStory;

public sealed record PaperCorrespondenceFacts(string MailboxAlias, string MailboxName, string MessageId, int ContentVersion,
    string Sender, string Subject, DateTimeOffset ReceivedAt, string? WebLink);

public sealed record PaperCorrespondence(PaperCorrespondenceFacts Facts, string? SavedSummary) : PaperStory
{
    /// <summary>The full message Copilot nominated for this story, or null when the edition shows only its summary.</summary>
    public PaperFullText? FullText { get; init; }
}

public sealed record PaperStatement(string Text, IReadOnlyList<string> ArticleIds);

public sealed record PaperCitation(string Id, string Url, string Publisher, bool ExcerptOnly);

public sealed record PaperReport(IReadOnlyList<PaperStatement> Statements, IReadOnlyList<PaperCitation> Sources,
    bool ConflictingReports) : PaperStory;
