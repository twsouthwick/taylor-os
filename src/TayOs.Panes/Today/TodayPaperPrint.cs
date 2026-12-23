using System.Globalization;
using TayOs.Services.Weather;
using TayOs.Today;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// The browser's measured one-sheet US Legal composition: which optional stories were left out and which full messages
/// were shortened to a labeled summary, or why no valid composition exists.
/// </summary>
public sealed record PaperPrintFit(string State, IReadOnlyList<string> Dropped, IReadOnlyList<string> Summarized, string? Reason)
{
    /// <summary>Calendar rows printed without their calendar name and location.</summary>
    public IReadOnlyList<string> Details { get; init; } = [];

    public const string Fits = "fits";
    public const string Overflow = "overflow";

    public bool IsValid => State == Fits;
}

/// <summary>
/// Stable print identities and fit priorities for an edition's stories. The lead, each event's time and title and the
/// nominated full messages are required. Feed stories are removed first, then other Needs you items, then calendar names
/// and locations, before any full message is shortened.
/// </summary>
public static class PaperPrint
{
    /// <summary>The masthead's forecast, such as "Seattle · High 12°C · Low 6°C · 40% chance of precipitation", or null without one.</summary>
    public static string? Weather(TodayPaperEdition edition)
    {
        if (edition.Weather.Items is not [var day, ..])
            return null;

        var unit = day.Fahrenheit ? "°F" : "°C";
        var parts = new List<string> { day.Place };
        if (day.High is { } high) parts.Add($"High {Whole(high)}{unit}");
        if (day.Low is { } low) parts.Add($"Low {Whole(low)}{unit}");
        if (day.PrecipitationChance is { } chance) parts.Add($"{Whole(chance)}% chance of precipitation");
        return string.Join(" · ", parts);
    }

    /// <summary>The forecast provider's required credit, printed wherever its forecast is.</summary>
    public static WeatherCredit? WeatherCredit(TodayPaperEdition edition) =>
        edition.Weather.Items is [var day, ..] ? day.Credit : null;

    /// <summary>A credit link as it prints on paper, without its scheme, such as "open-meteo.com".</summary>
    public static string PrintedLink(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        ? (uri.Host + uri.AbsolutePath).TrimEnd('/')
        : url;

    /// <summary>
    /// Why the masthead has no forecast, when one was expected. A Weather module that isn't added or an owner without a
    /// default place leaves the masthead quiet.
    /// </summary>
    public static IEnumerable<PaperSourceNotice> WeatherNotices(TodayPaperEdition edition) =>
        edition.Weather.Notices.Where(notice => notice.State is PaperSourceState.Failed or PaperSourceState.Stale);

    private static string Whole(double value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture);

    public static string Id(TodayPaperEdition edition, PaperStory story) => story switch
    {
        PaperCorrespondence mail when IndexOf(edition.Correspondence.Items, mail) is >= 0 and var i => $"mail-{i}",
        PaperReport news when IndexOf(edition.Reports.Items, news) is >= 0 and var i => $"news-{i}",
        PaperAppointment appointment when IndexOf(edition.Agenda.Items, appointment) is >= 0 and var i => $"agenda-{i}",
        PaperArticle => edition.Sections.Select(section => (section.Descriptor.Id, Index: IndexOf(section.Content.Items, story)))
            .Where(match => match.Index >= 0).Select(match => $"article-{match.Id}-{match.Index}").FirstOrDefault() ?? "lead",
        _ => "lead"
    };

    /// <summary>The reader view's element for a story, used to route from print omissions to the full text.</summary>
    public static string Anchor(TodayPaperEdition edition, PaperStory story) => $"paper-story-{Id(edition, story)}";

    public static string LeadLabel(TodayPaperEdition edition, PaperStory story)
    {
        var section = edition.Sections.FirstOrDefault(section => section.Content.Items.Any(item => ReferenceEquals(item, story)));
        return section?.Descriptor.Display?.LeadLabel ?? section?.Descriptor.Label ?? (story switch
        {
            PaperCorrespondence => LegacyDisplay(PaperSectionPresentation.Correspondence).LeadLabel,
            PaperReport => LegacyDisplay(PaperSectionPresentation.Reports).LeadLabel,
            PaperAppointment => LegacyDisplay(PaperSectionPresentation.Schedule).LeadLabel,
            _ => "Story"
        });
    }

    internal static PaperSectionDisplay Display(TodayPaperEdition edition, PaperSectionPresentation presentation) =>
        edition.Sections.FirstOrDefault(section => section.Descriptor.Presentation == presentation)?.Descriptor.Display
        ?? LegacyDisplay(presentation);

    // Stored editions from before contributors and vacant layout slots have no display descriptor.
    private static PaperSectionDisplay LegacyDisplay(PaperSectionPresentation presentation) => presentation switch
    {
        PaperSectionPresentation.Schedule => new("Today at a glance", "On the calendar", "Calendar",
            "No events today on your selected calendars.", Link: "./?pane=calendar", LinkLabel: "Open Calendar"),
        PaperSectionPresentation.Correspondence => new("Needs you", "From your Inbox", "Needs you", "No saved Needs you items.",
            "Copilot didn't choose any Inbox items for this edition.", "./?pane=mail", "Open Mail"),
        PaperSectionPresentation.Reports => new("Worth reading", "From your feeds", "News", "No saved stories match your News preferences.",
            "Copilot didn't choose any feed stories for this edition.", "./?pane=news", "Open News"),
        _ => throw new ArgumentOutOfRangeException(nameof(presentation)),
    };

    internal static IEnumerable<PaperSourceNotice> Notices(IEnumerable<PaperSourceNotice> notices, PaperSectionPresentation presentation) =>
        notices.Select(notice => notice != PaperSourceNotice.DisabledSection ? notice : notice with
        {
            Text = presentation switch
            {
                PaperSectionPresentation.Schedule => "Calendar is disabled.",
                PaperSectionPresentation.Correspondence => "Mail is disabled.",
                PaperSectionPresentation.Reports => "News is disabled.",
                _ => notice.Text,
            }
        });

    /// <summary>The order optional stories are removed in when a column overflows, highest first; null when required.</summary>
    public static int? DropRank(TodayPaperEdition edition, PaperStory story)
    {
        if (ReferenceEquals(story, edition.Lead) || story is PaperAppointment || story is PaperCorrespondence { FullText: not null })
            return null;
        var optional = edition.Correspondence.Items.Where(mail => mail.FullText is null).Cast<PaperStory>()
            .Concat(edition.Reports.Items)
            .Concat(edition.Sections.SelectMany(section => section.Content.Items.OfType<PaperArticle>()))
            .Where(item => !ReferenceEquals(item, edition.Lead)).ToList();
        var index = optional.FindIndex(item => ReferenceEquals(item, story));
        return index < 0 ? null : edition.Agenda.Items.Count + index + 1;
    }

    /// <summary>The removal order of an event's calendar name and location: after every optional story, latest event first.</summary>
    public static int DetailRank(TodayPaperEdition edition, int index) => index + 1;

    /// <summary>
    /// The order loaded full messages are shortened to their labeled summary once no optional story is left to remove
    /// from an overflowing column, highest first. The lead is shortened last.
    /// </summary>
    public static int? SummaryRank(TodayPaperEdition edition, PaperCorrespondence story) =>
        story.FullText is not { State: PaperFullTextState.Loaded } ? null
        : ReferenceEquals(story, edition.Lead) ? 0
        : IndexOf(edition.Correspondence.Items, story) + 1;

    public static string Subject(PaperCorrespondence story) => string.IsNullOrWhiteSpace(story.Facts.Subject) ? "(No subject)" : story.Facts.Subject;

    public static string Title(TodayPaperEdition edition, string id)
    {
        var dash = id.LastIndexOf('-');
        if (dash < 0 || !int.TryParse(id.AsSpan(dash + 1), out var index) || index < 0)
            return id;
        return id[..dash] switch
        {
            "mail" when index < edition.Correspondence.Items.Count => Subject(edition.Correspondence.Items[index]),
            "news" when index < edition.Reports.Items.Count => Shorten(edition.Reports.Items[index].Statements[0].Text),
            "agenda" when index < edition.Agenda.Items.Count => edition.Agenda.Items[index].Event.Title,
            "agenda-detail" when index < edition.Agenda.Items.Count => edition.Agenda.Items[index].Event.Title,
            _ => Find(edition, id) is PaperArticle article ? Shorten(article.Title) : id
        };
    }

    public static PaperStory? Find(TodayPaperEdition edition, string id)
    {
        var dash = id.LastIndexOf('-');
        if (dash < 0 || !int.TryParse(id.AsSpan(dash + 1), out var index) || index < 0)
            return null;
        if (id.StartsWith("article-", StringComparison.Ordinal) && dash >= 8)
        {
            var section = edition.Sections.FirstOrDefault(section => section.Descriptor.Id == id[8..dash]);
            return section is not null && index < section.Content.Items.Count ? section.Content.Items[index] : null;
        }
        return id[..dash] switch
        {
            "mail" when index < edition.Correspondence.Items.Count => edition.Correspondence.Items[index],
            "news" when index < edition.Reports.Items.Count => edition.Reports.Items[index],
            "agenda" or "agenda-detail" when index < edition.Agenda.Items.Count => edition.Agenda.Items[index],
            _ => null
        };
    }

    public static string? WebUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && uri.Host.Length > 0 && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

    internal static string? PaneLink(PaperSectionDisplay display) =>
        display.Link is { } link && link.StartsWith("./?pane=", StringComparison.Ordinal) ? link : null;

    private static string Shorten(string text) => text.Length <= 90 ? text : string.Concat(text.AsSpan(0, 89).TrimEnd(), "…");

    private static int IndexOf<T>(IReadOnlyList<T> items, T story) where T : class
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], story))
                return i;
        }
        return -1;
    }
}
