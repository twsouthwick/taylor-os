using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Feeds;
using TayOs.Plugins;
using Xunit;

namespace TayOs.Provider.Rss.Tests;

[Trait("Category", "Unit")]
public sealed class SiteSourceHelperTests
{
    [Fact]
    public void AddRssRegistersTheSiteHelpersInDisplayOrder()
    {
        var ids = Helpers().Select(helper => helper.Id).ToArray();

        Assert.Equal(["reddit", "hacker-news", "github", "mastodon", "bluesky"],
            ids.Where(id => id is "reddit" or "hacker-news" or "github" or "mastodon" or "bluesky"));
        Assert.All(Helpers(), helper =>
        {
            Assert.False(string.IsNullOrWhiteSpace(helper.Title));
            Assert.False(string.IsNullOrWhiteSpace(helper.Prompt));
        });
    }

    [Theory]
    [InlineData("r/dotnet", "dotnet")]
    [InlineData("/r/dotnet/", "dotnet")]
    [InlineData("R/Dot_Net2", "Dot_Net2")]
    [InlineData("dotnet", "dotnet")]
    [InlineData("https://www.reddit.com/r/dotnet/", "dotnet")]
    [InlineData("https://old.reddit.com/r/dotnet/comments/abc/title/?sort=new", "dotnet")]
    [InlineData("reddit.com/r/dotnet", "dotnet")]
    public async Task RedditMapsASubredditToItsFeedAndNewAndTopVariants(string input, string name)
    {
        var candidates = await ResolveAsync("reddit", input);

        Assert.Equal(
        [
            new(new Uri($"https://www.reddit.com/r/{name}/.rss"), $"r/{name}"),
            new(new Uri($"https://www.reddit.com/r/{name}/new/.rss"), $"r/{name}, newest posts"),
            new(new Uri($"https://www.reddit.com/r/{name}/top/.rss?t=day"), $"r/{name}, top posts today"),
        ], candidates);
    }

    [Theory]
    [InlineData("front page")]
    [InlineData("HN")]
    [InlineData("news.ycombinator.com")]
    [InlineData("https://news.ycombinator.com/")]
    [InlineData("https://news.ycombinator.com/news?p=2")]
    public async Task HackerNewsMapsTheFrontPageToItsFeed(string input) =>
        Assert.Equal([new(new Uri("https://news.ycombinator.com/rss"), "Hacker News front page")],
            await ResolveAsync("hacker-news", input));

    [Theory]
    [InlineData("dotnet/runtime", "dotnet", "runtime")]
    [InlineData("/twsouthwick/taylor-os/", "twsouthwick", "taylor-os")]
    [InlineData("https://github.com/dotnet/runtime", "dotnet", "runtime")]
    [InlineData("https://github.com/dotnet/runtime.git", "dotnet", "runtime")]
    [InlineData("github.com/dotnet/aspnetcore/releases/tag/v10.0.0", "dotnet", "aspnetcore")]
    [InlineData("https://www.github.com/a-b/x.y_z", "a-b", "x.y_z")]
    public async Task GitHubMapsARepositoryToItsReleaseTagAndCommitFeeds(string input, string owner, string repo)
    {
        var candidates = await ResolveAsync("github", input);

        var root = $"https://github.com/{owner}/{repo}";
        Assert.Equal(
        [
            new(new Uri($"{root}/releases.atom"), $"{owner}/{repo} releases"),
            new(new Uri($"{root}/tags.atom"), $"{owner}/{repo} tags"),
            new(new Uri($"{root}/commits.atom"), $"{owner}/{repo} commits on the default branch"),
        ], candidates);
    }

    [Theory]
    [InlineData("@alice@mastodon.social", "alice", "mastodon.social")]
    [InlineData("alice@Mastodon.Social", "alice", "mastodon.social")]
    [InlineData("https://hachyderm.io/@bob_2", "bob_2", "hachyderm.io")]
    [InlineData("https://hachyderm.io/@bob/112233", "bob", "hachyderm.io")]
    [InlineData("https://mastodon.social/users/carol", "carol", "mastodon.social")]
    [InlineData("https://mastodon.social/@dave@fosstodon.org", "dave", "fosstodon.org")]
    public async Task MastodonMapsAProfileToItsHomeServerFeed(string input, string user, string server) =>
        Assert.Equal([new(new Uri($"https://{server}/@{user}.rss"), $"@{user}@{server} on Mastodon")],
            await ResolveAsync("mastodon", input));

    [Theory]
    [InlineData("alice.bsky.social", "alice.bsky.social", "@alice.bsky.social")]
    [InlineData("@Alice.Bsky.Social", "alice.bsky.social", "@alice.bsky.social")]
    [InlineData("alice", "alice.bsky.social", "@alice.bsky.social")]
    [InlineData("example.com", "example.com", "@example.com")]
    [InlineData("https://bsky.app/profile/alice.bsky.social/post/3abc", "alice.bsky.social", "@alice.bsky.social")]
    [InlineData("https://bsky.app/profile/did:plc:abcdefghijklmnopqrstuvwx", "did:plc:abcdefghijklmnopqrstuvwx", "did:plc:abcdefghijklmnopqrstuvwx")]
    [InlineData("did:web:example.com", "did:web:example.com", "did:web:example.com")]
    public async Task BlueskyMapsAProfileToItsFeed(string input, string actor, string name) =>
        Assert.Equal([new(new Uri($"https://bsky.app/profile/{actor}/rss"), $"{name} on Bluesky")],
            await ResolveAsync("bluesky", input));

    [Theory]
    [InlineData("reddit", "http://www.reddit.com/r/dotnet", "https://")]
    [InlineData("reddit", "https://user:secret@www.reddit.com/r/dotnet", "password")]
    [InlineData("reddit", "https://www.reddit.com:8443/r/dotnet", "port")]
    [InlineData("reddit", "https://www.reddit.com/user/someone", "isn't a subreddit")]
    [InlineData("reddit", "https://reddit.example/r/dotnet", "isn't a Reddit link")]
    [InlineData("reddit", "r/a", "2 to 21")]
    [InlineData("reddit", "r/no-hyphens", "2 to 21")]
    [InlineData("reddit", "r/../../admin", "2 to 21")]
    [InlineData("hacker-news", "https://news.ycombinator.com/newest", "only for its front page")]
    [InlineData("hacker-news", "https://hn.example/", "isn't a Hacker News link")]
    [InlineData("hacker-news", "newest", "front page")]
    [InlineData("github", "dotnet", "owner/repo")]
    [InlineData("github", "a/b/c", "owner/repo")]
    [InlineData("github", "-bad/repo", "isn't a valid repository")]
    [InlineData("github", "bad--owner/repo", "isn't a valid repository")]
    [InlineData("github", "dotnet/run time", "isn't a valid repository")]
    [InlineData("github", "dotnet/..", "isn't a valid repository")]
    [InlineData("github", "https://github.com/settings/profile", "isn't a valid repository")]
    [InlineData("github", "https://github.com/dotnet", "isn't a repository")]
    [InlineData("github", "https://gitlab.com/owner/repo", "isn't a github.com link")]
    [InlineData("github", "http://github.com/dotnet/runtime", "https://")]
    [InlineData("mastodon", "alice", "@user@server")]
    [InlineData("mastodon", "@alice@localhost", "server name isn't valid")]
    [InlineData("mastodon", "@alice@127.0.0.1", "server name isn't valid")]
    [InlineData("mastodon", "@al ice@mastodon.social", "user name isn't valid")]
    [InlineData("mastodon", "https://mastodon.social/about", "isn't a Mastodon profile")]
    [InlineData("mastodon", "https://admin:pw@mastodon.social/@alice", "password")]
    [InlineData("bluesky", "https://bsky.app/search?q=x", "isn't a profile")]
    [InlineData("bluesky", "https://bsky.example/profile/alice.bsky.social", "isn't a bsky.app link")]
    [InlineData("bluesky", "did:plc:NOTVALID", "DID isn't valid")]
    [InlineData("bluesky", "bad_handle.bsky.social", "handle isn't valid")]
    [InlineData("bluesky", "10.0.0.1", "handle isn't valid")]
    [InlineData("bluesky", "alice.1example", "handle isn't valid")]
    [InlineData("bluesky", "did:web:127.0.0.1", "DID isn't valid")]
    [InlineData("bluesky", "did:web:localhost", "DID isn't valid")]
    [InlineData("bluesky", "did:web:---", "DID isn't valid")]
    [InlineData("bluesky", "did:web:Example.com", "DID isn't valid")]
    [InlineData("mastodon", "@alice@server.1example", "server name isn't valid")]
    public async Task InvalidInputGetsASpecificMessageAndNoCandidates(string helperId, string input, string message)
    {
        var pages = new NoPages();

        var resolution = await Helper(helperId).ResolveAsync(input, pages, default);

        Assert.Empty(resolution.Candidates);
        Assert.Contains(message, resolution.Failure, StringComparison.Ordinal);
        Assert.Equal(0, pages.Reads);
    }

    private static async Task<IReadOnlyList<FeedSourceCandidate>> ResolveAsync(string helperId, string input)
    {
        var pages = new NoPages();
        var resolution = await Helper(helperId).ResolveAsync(input, pages, default);
        Assert.Null(resolution.Failure);
        Assert.Equal(0, pages.Reads);
        Assert.All(resolution.Candidates, candidate => Assert.Equal(Uri.UriSchemeHttps, candidate.Url.Scheme));
        return resolution.Candidates;
    }

    private static IFeedSourceHelper Helper(string id) => Assert.Single(Helpers(), helper => helper.Id == id);

    private static IReadOnlyList<IFeedSourceHelper> Helpers()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddRss();
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();
        return scope.ServiceProvider.GetServices<IFeedSourceHelper>().InDisplayOrder();
    }

    private sealed class NoPages : IFeedSourcePageReader
    {
        public int Reads { get; private set; }

        public Task<FeedSourcePage> ReadAsync(Uri url, CancellationToken ct)
        {
            Reads++;
            throw new InvalidOperationException("Site helpers resolve input without reading pages.");
        }
    }
}
