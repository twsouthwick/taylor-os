using System.Net;
using System.Net.Sockets;

namespace TayOs.News;

internal sealed class InternalFeedsOptions
{
    public InternalFeedEntry[] InternalFeeds { get; set; } = [];
}

internal sealed class InternalFeedEntry
{
    public Guid OwnerId { get; set; }
    public string? Url { get; set; }
    public string? Address { get; set; }
}

internal sealed class InternalFeeds : IDisposable
{
    private readonly Dictionary<(Guid OwnerId, string Url), HttpClient> _clients;

    internal InternalFeeds(InternalFeedsOptions options, IInternalFeedDialer dialer)
    {
        var entries = Parse(options) ?? throw new InvalidOperationException("News:InternalFeeds contains an invalid entry.");
        _clients = entries.ToDictionary(pair => pair.Key, pair =>
        {
            var handler = PublicHttpFetcher.CreateHandler();
            handler.ConnectCallback = (context, ct) =>
                string.Equals(context.InitialRequestMessage.RequestUri?.AbsoluteUri, pair.Key.Url, StringComparison.Ordinal)
                    ? dialer.DialAsync(pair.Value, ct)
                    : throw new FeedInputException("The request does not match the configured internal feed URL.");
            return new HttpClient(handler);
        });
    }

    internal HttpClient? Find(Guid ownerId, Uri uri) => _clients.GetValueOrDefault((ownerId, uri.AbsoluteUri));

    internal string[] UrlsFor(Guid ownerId) =>
        _clients.Keys.Where(key => key.OwnerId == ownerId).Select(key => key.Url).ToArray();

    internal static bool IsValid(InternalFeedsOptions options) => Parse(options) is not null;

    private static Dictionary<(Guid OwnerId, string Url), IPEndPoint>? Parse(InternalFeedsOptions options)
    {
        Dictionary<(Guid OwnerId, string Url), IPEndPoint> entries = [];
        foreach (var entry in options.InternalFeeds)
        {
            if (entry.OwnerId == Guid.Empty || !IPAddress.TryParse(entry.Address, out var address) || !IsLanAddress(address))
            {
                return null;
            }

            Uri uri;
            try
            {
                uri = PublicHttpFetcher.ParseUrl(entry.Url, fromOpml: true);
            }
            catch (FeedInputException)
            {
                return null;
            }

            if (uri.HostNameType != UriHostNameType.Dns
                || !entries.TryAdd((entry.OwnerId, uri.AbsoluteUri), new IPEndPoint(address, uri.Port)))
            {
                return null;
            }
        }
        return entries;
    }

    private static bool IsLanAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 192 && bytes[1] == 168);
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }
    }
}

/// <summary>Dials an internal feed's pinned LAN endpoint directly.</summary>
internal sealed class PinnedEndpointDialer : IInternalFeedDialer
{
    public ValueTask<Stream> DialAsync(IPEndPoint pinned, CancellationToken ct) => PublicDestinationPolicy.DialAsync(pinned, ct);
}
