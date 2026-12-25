using System.Text.RegularExpressions;
using TayOs.Feeds;

namespace TayOs.Provider.Rss;

/// <summary>
/// Maps a GitHub repository name or link to its public release, tag and commit Atom feeds. Nothing is read to resolve
/// it, so the commits feed follows the repository's default branch.
/// </summary>
internal sealed partial class GitHubSourceHelper : IFeedSourceHelper
{
    private const string Invalid =
        "Enter a repository as owner/repo or paste its link, such as https://github.com/owner/repo.";

    // First path segments on github.com that are never a repository owner.
    private static readonly HashSet<string> ReservedOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "apps", "collections", "contact", "customer-stories", "enterprise", "events", "explore", "features",
        "issues", "login", "logout", "marketplace", "new", "notifications", "orgs", "organizations", "pricing", "pulls",
        "search", "security", "settings", "signup", "site", "sponsors", "topics", "trending", "users",
    };

    public string Id => "github";

    public string Title => "GitHub repository";

    public string Prompt => "Repository as owner/repo, or its link";

    public string? Placeholder => "dotnet/runtime";

    public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct) =>
        Task.FromResult(Resolve(input));

    private static FeedSourceResolution Resolve(string input)
    {
        string owner;
        string repo;
        if (SourceInput.TryReadLink(input, out var url, out var failure))
        {
            if (url is null)
            {
                return FeedSourceResolution.Failed(failure!);
            }
            if (SourceInput.Host(url) is not ("github.com" or "www.github.com"))
            {
                return FeedSourceResolution.Failed("That isn't a github.com link. " + Invalid);
            }
            if (SourceInput.Segments(url) is not [var first, var second, ..])
            {
                return FeedSourceResolution.Failed("That GitHub link isn't a repository. " + Invalid);
            }
            (owner, repo) = (first, second);
        }
        else if (input.Trim('/').Split('/') is [var first, var second])
        {
            (owner, repo) = (first, second);
        }
        else
        {
            return FeedSourceResolution.Failed(Invalid);
        }

        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            repo = repo[..^4];
        }
        if (ReservedOwners.Contains(owner) || !OwnerRegex().IsMatch(owner) || owner.Contains("--", StringComparison.Ordinal)
            || !RepoRegex().IsMatch(repo) || repo is "." or "..")
        {
            return FeedSourceResolution.Failed(
                "That isn't a valid repository. Owners use letters, digits and single hyphens; repository names use letters, digits, '.', '-' and '_'. " + Invalid);
        }

        var root = $"https://github.com/{owner}/{repo}";
        var name = $"{owner}/{repo}";
        return FeedSourceResolution.Found(
            new FeedSourceCandidate(new Uri($"{root}/releases.atom"), $"{name} releases"),
            new FeedSourceCandidate(new Uri($"{root}/tags.atom"), $"{name} tags"),
            new FeedSourceCandidate(new Uri($"{root}/commits.atom"), $"{name} commits on the default branch"));
    }

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?$")]
    private static partial Regex OwnerRegex();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepoRegex();
}
