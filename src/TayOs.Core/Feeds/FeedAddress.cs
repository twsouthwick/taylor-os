using System.Net;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Feeds;

public static class FeedAddress
{
    public const int MaxDocumentBytes = 1024 * 1024;

    public static Uri Parse(string? value, bool fromOpml = false)
    {
        value = value?.Trim();
        if (value is not { Length: > 0 and <= 2048 } || value.Any(char.IsControl)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.Port == 0)
        {
            throw new FeedInputException("Enter a valid HTTP or HTTPS feed URL (up to 2,048 characters).");
        }

        if (uri.UserInfo.Length != 0 || (fromOpml && uri.Query.Length != 0))
        {
            throw new FeedInputException(fromOpml
                ? "OPML URLs with user information or query strings aren't imported; they may contain credentials."
                : "Feed URLs cannot contain user information.");
        }

        if (IPAddress.TryParse(uri.IdnHost, out var ip) && !PublicDestinationPolicy.IsPublic(ip))
        {
            throw new FeedInputException("Destination blocked: the address is not public.");
        }

        var host = uri.IdnHost.TrimEnd('.');
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            throw new FeedInputException("Enter a valid HTTP or HTTPS feed hostname.");
        }

        var normalized = new UriBuilder(uri) { Host = host, Fragment = "" }.Uri;
        if (normalized.AbsoluteUri.Length > 2048)
        {
            throw new FeedInputException("The normalized URL exceeds 2,048 characters.");
        }

        return normalized;
    }
}
