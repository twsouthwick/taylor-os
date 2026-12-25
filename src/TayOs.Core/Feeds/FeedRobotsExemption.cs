namespace TayOs.Feeds;

/// <summary>
/// A feed address that News fetches without checking the publisher's robots.txt, for a publisher whose robots.txt
/// disallows a feed it serves to feed readers. Only the robots check is skipped: the SSRF, private-network, credential,
/// size, timeout and spacing rules still apply. Register one with <c>AddFeedRobotsExemption(prefix)</c>.
/// </summary>
public sealed record FeedRobotsExemption
{
    /// <param name="prefix">
    /// An HTTPS address with a path and no user info, query or fragment, such as
    /// <c>https://example.com/feeds/</c>. A path ending in <c>/</c> matches every path under it; any other path matches
    /// only itself, with any query.
    /// </param>
    public FeedRobotsExemption(Uri prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (!prefix.IsAbsoluteUri || prefix.Scheme != Uri.UriSchemeHttps || prefix.UserInfo.Length > 0
            || prefix.Query.Length > 0 || prefix.Fragment.Length > 0 || prefix.AbsolutePath == "/")
        {
            throw new ArgumentException("A robots exemption needs an HTTPS address with a path and no user info, query or fragment.",
                nameof(prefix));
        }
        Prefix = prefix;
    }

    public Uri Prefix { get; }

    /// <summary>Whether <paramref name="url"/> is on the prefix's exact origin and under its path.</summary>
    public bool Matches(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length > 0 || url.Port != Prefix.Port
            || !string.Equals(url.IdnHost, Prefix.IdnHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var path = Prefix.AbsolutePath;
        return path.EndsWith('/')
            ? url.AbsolutePath.StartsWith(path, StringComparison.Ordinal)
            : string.Equals(url.AbsolutePath, path, StringComparison.Ordinal);
    }
}
