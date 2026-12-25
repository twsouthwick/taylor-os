using System.Text;
using Microsoft.Extensions.Logging;
using TayOs.Plugins;

namespace TayOs.News;

/// <summary>
/// Runs registered <see cref="IFeedSourceHelper"/>s for the owner. Helpers read pages only through News's policy-checked
/// fetch, and every candidate they return is checked like a typed feed URL before the owner can preview it.
/// </summary>
internal sealed class NewsSourceHelpers(IEnumerable<IFeedSourceHelper> registered, PublicHttpFetcher fetcher,
    FeedSourceBinder binder, NewsSubscriptionStore store, ILogger<NewsSourceHelpers> logger) : INewsSourceHelpers
{
    internal const int MaxInputLength = 2048;
    internal const int MaxCandidates = 20;

    private readonly IReadOnlyList<IFeedSourceHelper> _helpers = registered.InDisplayOrder();

    public IReadOnlyList<NewsSourceHelperView> Helpers =>
        [.. _helpers.Select(helper => new NewsSourceHelperView(helper.Id, helper.Title, helper.Prompt, helper.Placeholder))];

    public async Task<IReadOnlyList<NewsSourceCandidateView>> ResolveAsync(string helperId, string input, CancellationToken ct)
    {
        var helper = _helpers.FirstOrDefault(helper => helper.Id == helperId)
            ?? throw new FeedInputException("This source helper isn't available. Choose another one.");
        input = input?.Trim() ?? "";
        if (input.Length is 0 or > MaxInputLength || input.Any(char.IsControl))
        {
            throw new FeedInputException($"Enter what {helper.Title} should look up, up to 2,048 characters.");
        }

        FeedSourceResolution resolution;
        try
        {
            resolution = await helper.ResolveAsync(input, new PageReader(fetcher), ct);
        }
        catch (FeedInputException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Feed source helper {HelperId} failed", helper.Id);
            throw new FeedInputException($"{helper.Title} couldn't look that up. Check what you entered and try again.");
        }

        if (resolution.Failure is { } failure)
        {
            throw new FeedInputException(failure);
        }
        if (resolution.Candidates.Count == 0)
        {
            throw new FeedInputException(
                $"No feed was found with {helper.Title}. Check what you entered, or follow the feed by its URL.");
        }

        var candidates = new List<NewsSourceCandidateView>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in resolution.Candidates.Take(MaxCandidates))
        {
            var label = string.IsNullOrWhiteSpace(candidate.Label) ? helper.Title : candidate.Label.Trim();
            try
            {
                var url = PublicHttpFetcher.ParseUrl(candidate.Url?.OriginalString).AbsoluteUri;
                if (seen.Add(url))
                {
                    candidates.Add(new(label, url));
                }
            }
            catch (FeedInputException ex)
            {
                // Don't reflect a blocked address, which may carry credentials or an internal host.
                candidates.Add(new(label, null, ex.Message));
            }
        }
        return candidates;
    }

    public async Task<NewsFeedPreview> PreviewAsync(string url, CancellationToken ct)
    {
        var uri = PublicHttpFetcher.ParseUrl(url);
        var feed = await binder.ValidateFeedAsync(uri, ct);
        var existing = await store.ExistingAsync([.. new[] { uri.AbsoluteUri, feed.Url }.Distinct(StringComparer.Ordinal)], ct);
        return new(feed.Url, feed.Metadata.Title, feed.Metadata.SiteUrl, existing.Count != 0);
    }

    private sealed class PageReader(PublicHttpFetcher fetcher) : IFeedSourcePageReader
    {
        public async Task<FeedSourcePage> ReadAsync(Uri url, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(url);
            var response = await fetcher.FetchAsync(PublicHttpFetcher.ParseUrl(url.OriginalString), ct);
            return new(response.FinalUrl, response.MediaType, Decode(response.Body, response.Charset));
        }

        private static string Decode(byte[] body, string? charset)
        {
            var encoding = Encoding.UTF8;
            if (!string.IsNullOrWhiteSpace(charset))
            {
                try
                {
                    encoding = Encoding.GetEncoding(charset.Trim('"', ' '));
                }
                catch (ArgumentException)
                {
                }
            }
            return encoding.GetString(body);
        }
    }
}
