using System.Net;

namespace TayOs.Services;

/// <summary>
/// Opens the connection for an owner's configured internal feed (<c>News:InternalFeeds</c>), and only that. News
/// chooses the internal route only for the configured owner and exact feed URL, checks the request URL again before
/// dialing, and passes only the configured private LAN endpoint. The dialer doesn't take part in public fetches,
/// redirects or route selection. The default dials <paramref name="pinned"/> with
/// <see cref="PublicDestinationPolicy.DialAsync"/>.
/// </summary>
public interface IInternalFeedDialer
{
    ValueTask<Stream> DialAsync(IPEndPoint pinned, CancellationToken ct);
}
