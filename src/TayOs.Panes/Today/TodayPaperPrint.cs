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
        PaperMailStory mail when IndexOf(edition.Mail.Items, mail) is >= 0 and var i => $"mail-{i}",
        PaperNewsStory news when IndexOf(edition.News.Items, news) is >= 0 and var i => $"news-{i}",
        PaperAppointment appointment when IndexOf(edition.Agenda.Items, appointment) is >= 0 and var i => $"agenda-{i}",
        _ => "lead"
    };

    /// <summary>The reader view's element for a story, used to route from print omissions to the full text.</summary>
    public static string Anchor(TodayPaperEdition edition, PaperStory story) => $"paper-story-{Id(edition, story)}";

    /// <summary>The order optional stories are removed in when a column overflows, highest first; null when required.</summary>
    public static int? DropRank(TodayPaperEdition edition, PaperStory story)
    {
        if (ReferenceEquals(story, edition.Lead) || story is PaperAppointment || story is PaperMailStory { FullText: not null })
            return null;
        var optional = edition.Mail.Items.Where(mail => mail.FullText is null).Cast<PaperStory>()
            .Concat(edition.News.Items).Where(item => !ReferenceEquals(item, edition.Lead)).ToList();
        var index = optional.FindIndex(item => ReferenceEquals(item, story));
        return index < 0 ? null : edition.Agenda.Items.Count + index + 1;
    }

    /// <summary>The removal order of an event's calendar name and location: after every optional story, latest event first.</summary>
    public static int DetailRank(TodayPaperEdition edition, int index) => index + 1;

    /// <summary>
    /// The order loaded full messages are shortened to their labeled summary once no optional story is left to remove
    /// from an overflowing column, highest first. The lead is shortened last.
    /// </summary>
    public static int? SummaryRank(TodayPaperEdition edition, PaperMailStory story) =>
        story.FullText is not { State: PaperFullTextState.Loaded } ? null
        : ReferenceEquals(story, edition.Lead) ? 0
        : IndexOf(edition.Mail.Items, story) + 1;

    public static string Subject(PaperMailStory story) => string.IsNullOrWhiteSpace(story.Facts.Subject) ? "(No subject)" : story.Facts.Subject;

    public static string Title(TodayPaperEdition edition, string id)
    {
        var dash = id.LastIndexOf('-');
        if (dash < 0 || !int.TryParse(id.AsSpan(dash + 1), out var index) || index < 0)
            return id;
        return id[..dash] switch
        {
            "mail" when index < edition.Mail.Items.Count => Subject(edition.Mail.Items[index]),
            "news" when index < edition.News.Items.Count => Shorten(edition.News.Items[index].Statements[0].Text),
            "agenda" when index < edition.Agenda.Items.Count => edition.Agenda.Items[index].Event.Title,
            "agenda-detail" when index < edition.Agenda.Items.Count => edition.Agenda.Items[index].Event.Title,
            _ => id
        };
    }

    public static PaperStory? Find(TodayPaperEdition edition, string id)
    {
        var dash = id.LastIndexOf('-');
        if (dash < 0 || !int.TryParse(id.AsSpan(dash + 1), out var index) || index < 0)
            return null;
        return id[..dash] switch
        {
            "mail" when index < edition.Mail.Items.Count => edition.Mail.Items[index],
            "news" when index < edition.News.Items.Count => edition.News.Items[index],
            "agenda" or "agenda-detail" when index < edition.Agenda.Items.Count => edition.Agenda.Items[index],
            _ => null
        };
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
