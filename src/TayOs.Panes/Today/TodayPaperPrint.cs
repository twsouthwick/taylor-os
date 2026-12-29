using System.Globalization;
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
/// nominated full messages are required. Optional editorial stories are removed before retained article rows, then
/// calendar names and locations, before any full message is shortened.
/// </summary>
public static class PaperPrint
{
    /// <summary>
    /// The masthead's forecast, such as "Seattle · High 12°C · Low 6°C · 40% chance of precipitation", or null without one.
    /// The provider's credit is shown in the Weather pane.
    /// </summary>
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

    /// <summary>
    /// Why the masthead has no forecast, when one was expected. A Weather module that isn't added or an owner without a
    /// default place leaves the masthead quiet.
    /// </summary>
    public static IEnumerable<PaperSourceNotice> WeatherNotices(TodayPaperEdition edition) =>
        edition.Weather.Notices.Where(notice => notice.State is PaperSourceState.Failed or PaperSourceState.Stale);

    private static string Whole(double value) => Math.Round(value).ToString("0", CultureInfo.InvariantCulture);

    internal static IEnumerable<PaperEditionSection> Sections(TodayPaperEdition edition, PaperSectionPresentation presentation) =>
        edition.Sections.Where(section => section.Descriptor.Presentation == presentation);

    internal static PaperEditionSection? SectionFor(TodayPaperEdition edition, PaperStory story) =>
        edition.Sections.FirstOrDefault(section => IndexOf(section.Content.Items, story) >= 0);

    public static string Id(TodayPaperEdition edition, PaperStory story) =>
        SectionFor(edition, story) is { } section
            ? $"{section.Descriptor.Id}-{IndexOf(section.Content.Items, story)}"
            : throw new ArgumentException("The story doesn't belong to this edition.", nameof(story));

    /// <summary>The reader view's element for a story, used to route from print omissions to the full text.</summary>
    public static string Anchor(TodayPaperEdition edition, PaperStory story) => $"paper-story-{Id(edition, story)}";

    public static string LeadLabel(TodayPaperEdition edition, PaperStory story)
    {
        var descriptor = SectionFor(edition, story)?.Descriptor;
        return descriptor?.Display?.LeadLabel ?? descriptor?.Label ?? "Story";
    }

    internal static string Heading(PaperEditionSection section) => section.Descriptor.Display?.Heading ?? section.Descriptor.Label;

    internal static string? EmptyText(TodayPaperEdition edition, PaperEditionSection section) =>
        section.Content.Items.Count != 0 ? null
        : edition.Curation is not null && section.Descriptor.Display?.Unselected is { } unselected ? unselected
        : section.Content.Notices.Count == 0 ? section.Descriptor.Display?.Empty : null;

    private static IEnumerable<T> Stories<T>(TodayPaperEdition edition) where T : PaperStory =>
        edition.Sections.SelectMany(section => section.Content.Items).OfType<T>();

    /// <summary>The order optional stories are removed in when a column overflows, highest first; null when required.</summary>
    public static int? DropRank(TodayPaperEdition edition, PaperStory story)
    {
        if (ReferenceEquals(story, edition.Lead) || story is PaperAppointment || story is PaperCorrespondence { FullText: not null })
            return null;
        var optional = edition.Sections.Where(section => section.Descriptor.KeepAll)
            .SelectMany(section => section.Content.Items.OfType<PaperArticle>()).Cast<PaperStory>()
            .Concat(Stories<PaperCorrespondence>(edition).Where(mail => mail.FullText is null))
            .Concat(Stories<PaperReport>(edition))
            .Concat(edition.Sections.Where(section => !section.Descriptor.KeepAll)
                .SelectMany(section => section.Content.Items.OfType<PaperArticle>()))
            .Where(item => !ReferenceEquals(item, edition.Lead)).ToList();
        var index = optional.FindIndex(item => ReferenceEquals(item, story));
        return index < 0 ? null : Stories<PaperAppointment>(edition).Count() + index + 1;
    }

    /// <summary>The removal order of an event's calendar name and location: after every optional story, latest event first.</summary>
    public static int DetailRank(TodayPaperEdition edition, PaperAppointment story) =>
        IndexOf(Stories<PaperAppointment>(edition).ToArray(), story) + 1;

    internal static string DetailId(TodayPaperEdition edition, PaperAppointment story) => $"{Id(edition, story)}:detail";

    /// <summary>
    /// The order loaded full messages are shortened to their labeled summary once no optional story is left to remove
    /// from an overflowing column, highest first. The lead is shortened last.
    /// </summary>
    public static int? SummaryRank(TodayPaperEdition edition, PaperCorrespondence story) =>
        story.FullText is not { State: PaperFullTextState.Loaded } ? null
        : ReferenceEquals(story, edition.Lead) ? 0
        : IndexOf(Stories<PaperCorrespondence>(edition).ToArray(), story) + 1;

    public static string Subject(PaperCorrespondence story) => string.IsNullOrWhiteSpace(story.Facts.Subject) ? "(No subject)" : story.Facts.Subject;

    public static string Title(TodayPaperEdition edition, string id) => Find(edition, id) switch
    {
        PaperCorrespondence story => Subject(story),
        PaperReport { Statements: [var first, ..] } => Shorten(first.Text),
        PaperAppointment story => story.Event.Title,
        PaperArticle story => Shorten(story.Title),
        _ => id,
    };

    public static PaperStory? Find(TodayPaperEdition edition, string id)
    {
        const string detailSuffix = ":detail";
        var detail = id.EndsWith(detailSuffix, StringComparison.Ordinal);
        if (detail)
            id = id[..^detailSuffix.Length];
        var dash = id.LastIndexOf('-');
        if (dash < 0 || !int.TryParse(id.AsSpan(dash + 1), out var index) || index < 0)
            return null;
        var section = edition.Sections.FirstOrDefault(section => section.Descriptor.Id == id[..dash]);
        var story = section is not null && index < section.Content.Items.Count ? section.Content.Items[index] : null;
        return !detail || story is PaperAppointment ? story : null;
    }

    public static string? WebUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "https" or "http" && uri.Host.Length > 0 && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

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
