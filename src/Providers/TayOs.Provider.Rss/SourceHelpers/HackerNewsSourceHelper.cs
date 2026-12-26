using TayOs.Feeds;

namespace TayOs.Provider.Rss;

/// <summary>Maps Hacker News's front page to its public RSS feed. Nothing is read to resolve it.</summary>
internal sealed class HackerNewsSourceHelper : IFeedSourceHelper
{
    internal const string FrontPageFeed = "https://news.ycombinator.com/rss";

    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        "front page", "frontpage", "front", "hn", "hacker news", "hackernews", "news.ycombinator.com",
    };

    public string Id => "hacker-news";

    public string Title => "Hacker News";

    public string Prompt => "Type front page, or paste the Hacker News front page link";

    public string? Placeholder => "front page";

    public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct) =>
        Task.FromResult(Resolve(input));

    private static FeedSourceResolution Resolve(string input)
    {
        if (SourceInput.TryReadLink(input, out var url, out var failure))
        {
            if (url is null)
            {
                return FeedSourceResolution.Failed(failure!);
            }
            if (SourceInput.Host(url) != "news.ycombinator.com")
            {
                return FeedSourceResolution.Failed("That isn't a Hacker News link. Paste https://news.ycombinator.com/ or type front page.");
            }
            if (SourceInput.Segments(url) is not ([] or ["news"] or ["index"] or ["rss"]))
            {
                return FeedSourceResolution.Failed(
                    "Hacker News publishes a feed only for its front page. Paste https://news.ycombinator.com/ or type front page.");
            }
        }
        else if (!Names.Contains(input.TrimEnd('/')))
        {
            return FeedSourceResolution.Failed("Type front page to follow the Hacker News front page.");
        }

        return FeedSourceResolution.Found(new FeedSourceCandidate(new Uri(FrontPageFeed), "Hacker News front page"));
    }
}
