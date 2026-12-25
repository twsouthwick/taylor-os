using TayOs.Feeds;
using TayOs.Services;

namespace TayOs.Provider.Rss;

internal sealed class WsdotSourceHelper : IFeedSourceHelper
{
    private const string Homepage = "https://wsdot.wa.gov";
    private static readonly Uri FeedUrl = new($"{Homepage}/rss.xml");

    public string Id => "wsdot-news";
    public IntegrationProvider Provider => RssFeedProvider.Registration;

    public string Title => "WSDOT news";

    public string Prompt => "Type WSDOT or paste the official WSDOT homepage";

    public string Placeholder => $"{Homepage}/";

    public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct)
    {
        var value = input.Trim();
        return Task.FromResult(value.Equals("WSDOT", StringComparison.OrdinalIgnoreCase)
            || value.Equals(Homepage, StringComparison.OrdinalIgnoreCase)
            || value.Equals(Placeholder, StringComparison.OrdinalIgnoreCase)
            ? FeedSourceResolution.Found(new FeedSourceCandidate(FeedUrl, Title))
            : FeedSourceResolution.Failed($"Type WSDOT or paste {Placeholder} to find WSDOT news."));
    }
}
