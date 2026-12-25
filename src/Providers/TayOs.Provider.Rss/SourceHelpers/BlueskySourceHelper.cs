using System.Text.RegularExpressions;
using TayOs.Feeds;

namespace TayOs.Provider.Rss;

/// <summary>
/// Maps a Bluesky handle, DID or profile link to the profile's public RSS feed on bsky.app. Nothing is read to resolve
/// it. A bare name is read as a <c>.bsky.social</c> handle.
/// </summary>
internal sealed partial class BlueskySourceHelper : IFeedSourceHelper
{
    private const string Invalid =
        "Enter a Bluesky handle, such as alice.bsky.social or a custom domain, or paste the profile's https://bsky.app/profile/… link.";

    public string Id => "bluesky";

    public string Title => "Bluesky";

    public string Prompt => "Bluesky handle or profile link";

    public string? Placeholder => "alice.bsky.social";

    public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct) =>
        Task.FromResult(Resolve(input));

    private static FeedSourceResolution Resolve(string input)
    {
        string actor;
        if (SourceInput.TryReadLink(input, out var url, out var failure))
        {
            if (url is null)
            {
                return FeedSourceResolution.Failed(failure!);
            }
            if (SourceInput.Host(url) is not ("bsky.app" or "www.bsky.app"))
            {
                return FeedSourceResolution.Failed("That isn't a bsky.app link. " + Invalid);
            }
            if (SourceInput.Segments(url) is not ["profile", var segment, ..])
            {
                return FeedSourceResolution.Failed("That Bluesky link isn't a profile. " + Invalid);
            }
            actor = segment;
        }
        else
        {
            actor = input.TrimStart('@');
        }

        if (actor.StartsWith("did:", StringComparison.OrdinalIgnoreCase))
        {
            if (PlcDidRegex().IsMatch(actor))
            {
                return Found(actor, actor);
            }
            if (actor.StartsWith("did:web:", StringComparison.Ordinal) && SourceInput.IsDomainName(actor[8..], out var web)
                && actor[8..] == web)
            {
                return Found(actor, actor);
            }
            return FeedSourceResolution.Failed("That DID isn't valid. " + Invalid);
        }

        if (!actor.Contains('.') && NameRegex().IsMatch(actor))
        {
            actor += ".bsky.social";
        }
        if (!SourceInput.IsDomainName(actor, out var handle))
        {
            return FeedSourceResolution.Failed("That handle isn't valid. " + Invalid);
        }
        return Found(handle, "@" + handle);
    }

    private static FeedSourceResolution Found(string actor, string name) =>
        FeedSourceResolution.Found(new FeedSourceCandidate(new Uri($"https://bsky.app/profile/{actor}/rss"), $"{name} on Bluesky"));

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$")]
    private static partial Regex NameRegex();

    [GeneratedRegex("^did:plc:[a-z2-7]{24}$")]
    private static partial Regex PlcDidRegex();
}
