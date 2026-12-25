using System.Text.RegularExpressions;
using TayOs.Feeds;
using TayOs.Services.News;

namespace TayOs.Provider.Rss;

/// <summary>
/// Turns a YouTube channel or playlist link into its public Atom feed. Channel IDs and playlists map directly; a handle
/// or custom channel link is resolved with one policy-checked read of the channel page. No API key or sign-in is used.
/// </summary>
internal sealed partial class YouTubeSourceHelper : IFeedSourceHelper
{
    internal const int MaxPageCharacters = 1024 * 1024;
    // YouTube's robots.txt disallows its feeds, which it serves for feed readers; AddRss() exempts this address.
    internal const string FeedBase = "https://www.youtube.com/feeds/videos.xml";
    private const string AskForChannelLink =
        "Paste the channel's https://www.youtube.com/channel/UC… link instead. On YouTube, open the channel's About panel and choose Share channel, then Copy channel ID.";
    private const string NotAChannel =
        "That isn't a channel or playlist link. Open the channel or playlist on YouTube and copy its link.";

    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "youtube.com", "www.youtube.com", "m.youtube.com",
    };

    // First path segments on youtube.com that are never a channel.
    private static readonly HashSet<string> ReservedSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "watch", "shorts", "live", "embed", "results", "feed", "feeds", "playlist", "account", "redirect", "signin",
        "logout", "premium", "gaming", "hashtag", "post", "source", "about", "t", "s", "howyoutubeworks", "kids",
    };

    public string Id => "youtube";

    public string Title => "YouTube";

    public string Prompt => "YouTube channel or playlist link";

    public string? Placeholder => "https://www.youtube.com/@handle";

    public async Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct)
    {
        if (input.StartsWith('@'))
        {
            input = "https://www.youtube.com/" + input;
        }
        else if (!input.Contains("://", StringComparison.Ordinal))
        {
            input = "https://" + input;
        }

        if (!Uri.TryCreate(input, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
            || !Hosts.Contains(url.IdnHost.TrimEnd('.')))
        {
            return FeedSourceResolution.Failed(
                "Enter a YouTube channel or playlist link, such as https://www.youtube.com/@handle or a link with ?list=.");
        }

        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        var query = ParseQuery(url.Query);
        var feedPath = segments is ["feeds", "videos.xml"];

        if (query.TryGetValue("list", out var list) || (feedPath && query.TryGetValue("playlist_id", out list)))
        {
            return Playlist(list);
        }
        var id = feedPath ? query.GetValueOrDefault("channel_id") : segments is ["channel", var segment, ..] ? segment : null;
        if (id is not null)
        {
            return ChannelIdRegex().IsMatch(id) ? Channel(id, "YouTube channel")
                : FeedSourceResolution.Failed("That channel ID isn't valid. " + AskForChannelLink);
        }
        if (segments.Length == 0 || ReservedSegments.Contains(segments[0]))
        {
            return FeedSourceResolution.Failed(NotAChannel);
        }

        string path;
        string name;
        if (segments[0].StartsWith('@'))
        {
            if (!HandleRegex().IsMatch(segments[0]))
            {
                return FeedSourceResolution.Failed("That channel handle isn't valid. " + AskForChannelLink);
            }
            name = segments[0];
            path = "@" + Uri.EscapeDataString(name[1..]);
        }
        else if (segments is ["c" or "user", var custom, ..] && NameRegex().IsMatch(custom))
        {
            name = custom;
            path = $"{segments[0].ToLowerInvariant()}/{custom}";
        }
        else if (NameRegex().IsMatch(segments[0]))
        {
            name = segments[0];
            path = name;
        }
        else
        {
            return FeedSourceResolution.Failed(NotAChannel);
        }

        FeedSourcePage page;
        try
        {
            page = await pages.ReadAsync(new Uri($"https://www.youtube.com/{path}"), ct);
        }
        catch (FeedInputException ex)
        {
            return FeedSourceResolution.Failed($"The channel page couldn't be read: {ex.Message} {AskForChannelLink}");
        }

        if (!Hosts.Contains(page.Url.IdnHost.TrimEnd('.')) || page.Text.Length > MaxPageCharacters
            || FindChannelId(page.Text) is not { } channelId)
        {
            return FeedSourceResolution.Failed("The channel ID couldn't be found on that page. " + AskForChannelLink);
        }
        return Channel(channelId, $"YouTube channel {name}");
    }

    // Reads only the page's own channel ID, from its canonical link or channel metadata, so IDs of other channels on
    // the page, such as recommendations, are never picked up.
    private static string? FindChannelId(string html)
    {
        foreach (var pattern in new[] { CanonicalRegex(), MetaChannelIdRegex(), OgUrlRegex(), ExternalIdRegex() })
        {
            if (pattern.Match(html) is { Success: true } match)
            {
                return match.Groups["id"].Value;
            }
        }
        return null;
    }

    private static FeedSourceResolution Playlist(string id)
    {
        // RD… playlists are generated mixes, which have no feed.
        if (!PlaylistIdRegex().IsMatch(id) || id.StartsWith("RD", StringComparison.Ordinal))
        {
            return FeedSourceResolution.Failed(
                "That playlist can't be followed. Use a public playlist's link; mixes, Watch later and Liked videos have no feed.");
        }
        return FeedSourceResolution.Found(new FeedSourceCandidate(new Uri($"{FeedBase}?playlist_id={id}"), "YouTube playlist"));
    }

    private static FeedSourceResolution Channel(string id, string label) =>
        FeedSourceResolution.Found(new FeedSourceCandidate(new Uri($"{FeedBase}?channel_id={id}"), label));

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            values.TryAdd(Uri.UnescapeDataString(parts[0]), parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : "");
        }
        return values;
    }

    [GeneratedRegex("^UC[A-Za-z0-9_-]{22}$")]
    private static partial Regex ChannelIdRegex();

    [GeneratedRegex("^[A-Za-z0-9_-]{12,64}$")]
    private static partial Regex PlaylistIdRegex();

    [GeneratedRegex(@"^@[\p{L}\p{M}\p{N}._·-]{3,100}$")]
    private static partial Regex HandleRegex();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex NameRegex();

    [GeneratedRegex("""<link\s+rel=["']canonical["']\s+href=["']https://www\.youtube\.com/channel/(?<id>UC[A-Za-z0-9_-]{22})["']""",
        RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CanonicalRegex();

    [GeneratedRegex("""<meta\s+itemprop=["'](?:channelId|identifier)["']\s+content=["'](?<id>UC[A-Za-z0-9_-]{22})["']""",
        RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MetaChannelIdRegex();

    [GeneratedRegex("""<meta\s+property=["']og:url["']\s+content=["']https://www\.youtube\.com/channel/(?<id>UC[A-Za-z0-9_-]{22})["']""",
        RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex OgUrlRegex();

    [GeneratedRegex("\"externalId\"\\s*:\\s*\"(?<id>UC[A-Za-z0-9_-]{22})\"", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ExternalIdRegex();
}
