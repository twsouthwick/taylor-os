using System.Text.RegularExpressions;
using TayOs.Feeds;

namespace TayOs.Provider.Rss;

/// <summary>Maps a subreddit name or link to Reddit's public subreddit feeds. Nothing is read to resolve it.</summary>
internal sealed partial class RedditSourceHelper : IFeedSourceHelper
{
    private const string Invalid =
        "Enter a subreddit as r/name or paste its link, such as https://www.reddit.com/r/name. Subreddit names use 2 to 21 letters, digits or underscores.";

    private static readonly HashSet<string> Hosts = new(StringComparer.Ordinal)
    {
        "reddit.com", "www.reddit.com", "old.reddit.com", "new.reddit.com", "m.reddit.com", "np.reddit.com",
    };

    public string Id => "reddit";

    public string Title => "Reddit";

    public string Prompt => "Subreddit name or link";

    public string? Placeholder => "r/dotnet";

    public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct) =>
        Task.FromResult(Resolve(input));

    private static FeedSourceResolution Resolve(string input)
    {
        string name;
        if (SourceInput.TryReadLink(input, out var url, out var failure))
        {
            if (url is null)
            {
                return FeedSourceResolution.Failed(failure!);
            }
            if (!Hosts.Contains(SourceInput.Host(url)))
            {
                return FeedSourceResolution.Failed("That isn't a Reddit link. " + Invalid);
            }
            if (SourceInput.Segments(url) is not ["r", var segment, ..])
            {
                return FeedSourceResolution.Failed("That Reddit link isn't a subreddit. Open the subreddit and copy its link.");
            }
            name = segment;
        }
        else
        {
            name = input.TrimStart('/');
            if (name.StartsWith("r/", StringComparison.OrdinalIgnoreCase))
            {
                name = name[2..];
            }
            name = name.TrimEnd('/');
        }

        if (!NameRegex().IsMatch(name))
        {
            return FeedSourceResolution.Failed(Invalid);
        }

        var feed = $"https://www.reddit.com/r/{name}";
        return FeedSourceResolution.Found(
            new FeedSourceCandidate(new Uri($"{feed}/.rss"), $"r/{name}"),
            new FeedSourceCandidate(new Uri($"{feed}/new/.rss"), $"r/{name}, newest posts"),
            new FeedSourceCandidate(new Uri($"{feed}/top/.rss?t=day"), $"r/{name}, top posts today"));
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_]{1,20}$")]
    private static partial Regex NameRegex();
}
