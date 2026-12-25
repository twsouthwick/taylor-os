using System.Text.RegularExpressions;
using TayOs.Feeds;

namespace TayOs.Provider.Rss;

/// <summary>
/// Maps a Mastodon address or profile link to the profile's public RSS feed on its home server. Nothing is read to
/// resolve it.
/// </summary>
internal sealed partial class MastodonSourceHelper : IFeedSourceHelper
{
    private const string Invalid =
        "Enter a Mastodon address as @user@server, such as @alice@mastodon.social, or paste the profile's link.";

    public string Id => "mastodon";

    public string Title => "Mastodon";

    public string Prompt => "Mastodon address or profile link";

    public string? Placeholder => "@user@mastodon.social";

    public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct) =>
        Task.FromResult(Resolve(input));

    private static FeedSourceResolution Resolve(string input)
    {
        string user;
        string server;
        if (SourceInput.TryReadLink(input, out var url, out var failure))
        {
            if (url is null)
            {
                return FeedSourceResolution.Failed(failure!);
            }
            server = SourceInput.Host(url);
            switch (SourceInput.Segments(url))
            {
                // A remote profile viewed on another server: https://viewing.server/@user@home.server
                case [var segment, ..] when segment.StartsWith('@') && segment.IndexOf('@', 1) is > 1 and var at:
                    user = segment[1..at];
                    server = segment[(at + 1)..];
                    break;
                case [var segment, ..] when segment.StartsWith('@'):
                    user = segment[1..];
                    break;
                case ["users", var segment, ..]:
                    user = segment;
                    break;
                default:
                    return FeedSourceResolution.Failed("That link isn't a Mastodon profile. " + Invalid);
            }
        }
        else if (input.TrimStart('@').Split('@') is [var name, var host])
        {
            (user, server) = (name, host);
        }
        else
        {
            return FeedSourceResolution.Failed(Invalid);
        }

        if (!UserRegex().IsMatch(user))
        {
            return FeedSourceResolution.Failed("That user name isn't valid. Mastodon user names use letters, digits and underscores. " + Invalid);
        }
        if (!SourceInput.IsDomainName(server, out var domain))
        {
            return FeedSourceResolution.Failed("That server name isn't valid. " + Invalid);
        }

        return FeedSourceResolution.Found(
            new FeedSourceCandidate(new Uri($"https://{domain}/@{user}.rss"), $"@{user}@{domain} on Mastodon"));
    }

    [GeneratedRegex("^[A-Za-z0-9_](?:[A-Za-z0-9_.-]{0,62}[A-Za-z0-9_])?$")]
    private static partial Regex UserRegex();
}
