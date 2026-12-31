using System.Text.Json.Serialization;
using TayOs.Images;
using TayOs.Services;

namespace TayOs.Today;

public sealed record TodayPaperEdition(DateTimeOffset PreparedAt, TimeZoneInfo Zone, string? ZoneNotice,
    IReadOnlyList<PaperEditionSection> Sections, PaperStory? Lead)
{
    public DateOnly Date => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(PreparedAt, Zone).DateTime);

    /// <summary>Copilot's validated editorial choices, or null for the edition built straight from saved sources.</summary>
    public PaperCuration? Curation { get; init; }

    public IReadOnlyList<PaperMastheadContent> Masthead { get; init; } = [];

    /// <summary>When the next saved story or the curation expires, or null when nothing in the edition expires.</summary>
    [JsonIgnore]
    public DateTimeOffset? NextExpiresAt => Sections.SelectMany(section => section.Content.Items).Append(Lead)
        .Select(story => story?.ExpiresAt).Append(Curation?.ExpiresAt).Min();

    public static TodayPaperEdition FromSections(DateTimeOffset preparedAt, TimeZoneInfo zone, string? zoneNotice,
        IReadOnlyList<PaperEditionSection> sections, PaperStory? lead) =>
        new(preparedAt, zone, zoneNotice, sections, lead);
}

public sealed record PaperMastheadContent(string? Text, string? Notice = null);

public enum PaperSectionPresentation { Articles, Schedule, Correspondence, Reports }

public sealed record PaperSectionDescriptor(string Id, string Label, int Order,
    PaperSectionPresentation Presentation = PaperSectionPresentation.Articles, bool KeepAll = false,
    PaperSectionDisplay? Display = null);

public sealed record PaperSectionDisplay(string Heading, string Kicker, string LeadLabel,
    string Empty, string? Unselected = null, string? PaneId = null, string? LinkLabel = null)
{
    public string? UnavailableStoryLinkLabel { get; init; }
    public string? UnavailableStoryPrintNote { get; init; }
    public string? PrintStorySingular { get; init; }
    public string? PrintStoryPlural { get; init; }
}

public sealed record PaperEditionSection(PaperSectionDescriptor Descriptor, PaperSection<PaperStory> Content);

public enum PaperLayout { FrontPage, DeskEdition }

/// <summary>
/// What Copilot chose for a curated edition. The stories themselves stay the saved, attributed sources; only the order,
/// lead, layout and this standfirst come from the model.
/// </summary>
public sealed record PaperCuration(DateTimeOffset CuratedAt, string Standfirst, PaperLayout Layout)
{
    /// <summary>When the curation expires with the earliest-expiring source Copilot saw; the edition then reads as uncurated.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ExpiresAt { get; init; }
}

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
public abstract record PaperStory
{
    /// <summary>Marks a story that must never reach the model or a saved edition, such as presence or health detail.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Sensitive { get; init; }

    /// <summary>
    /// The alias of the connected account the story came from, so Today applies that account's data-use policy. A story
    /// whose account no longer resolves is treated as display-only.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceAccount { get; init; }

    /// <summary>When a saved copy stops being shown, set from the source account's maximum cache age.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ExpiresAt { get; init; }
}

public sealed record PaperArticle(string Title, string Text, string? Url = null) : PaperStory
{
    /// <summary>
    /// One of the owner's account images, saved as its reference. The edition never holds image bytes or a resolved URL,
    /// and curation can't set it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AccountImageReference? Image { get; init; }
}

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
