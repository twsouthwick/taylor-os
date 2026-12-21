using MimeKit;

namespace TayOs.Mail;

/// <summary>Reads the one-click unsubscribe endpoint from a message's protocol headers (RFC 2369 and RFC 8058).</summary>
internal static class OneClickUnsubscribeHeaders
{
    public const string List = "List-Unsubscribe";
    public const string Post = "List-Unsubscribe-Post";
    public const string OneClick = "List-Unsubscribe=One-Click";
    private const int MaxListLength = 4096;

    /// <summary>
    /// Whether <paramref name="headers"/> opts into one-click unsubscribe: each header appears exactly once and
    /// <c>List-Unsubscribe-Post</c> is <c>List-Unsubscribe=One-Click</c>. Links in bodies, <c>mailto:</c> and bare list
    /// addresses never do.
    /// </summary>
    public static bool HasOneClickHeaders(HeaderList headers, out string list)
    {
        list = "";
        string? listValue = null, postValue = null;
        foreach (var header in headers)
        {
            if (header.Field.Equals(List, StringComparison.OrdinalIgnoreCase))
            {
                if (listValue is not null) return false;
                listValue = header.Value;
            }
            else if (header.Field.Equals(Post, StringComparison.OrdinalIgnoreCase))
            {
                if (postValue is not null) return false;
                postValue = header.Value;
            }
        }
        if (postValue?.Trim() != OneClick || listValue is null)
        {
            return false;
        }
        list = listValue;
        return true;
    }

    /// <summary>
    /// The single HTTPS address in a <c>List-Unsubscribe</c> value, normalized by <see cref="PublicDestinationPolicy"/> and on
    /// the default port. <c>mailto:</c> addresses are ignored; any other scheme, a second HTTPS address or a malformed list
    /// yields null.
    /// </summary>
    public static Uri? ReadEndpoint(string list)
    {
        if (list.Length is 0 or > MaxListLength)
        {
            return null;
        }

        Uri? endpoint = null;
        var remaining = list.AsSpan().Trim();
        while (!remaining.IsEmpty)
        {
            var end = remaining.IndexOf('>');
            if (end < 2 || remaining[0] != '<')
            {
                return null;
            }
            var url = remaining[1..end].ToString();
            if (url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                return null;
            }
            if (uri.Scheme == Uri.UriSchemeHttps)
            {
                if (endpoint is not null || !uri.IsDefaultPort
                    || !PublicDestinationPolicy.TryNormalize(uri, requireHttps: true, out var normalized))
                {
                    return null;
                }
                endpoint = normalized;
            }
            else if (uri.Scheme != Uri.UriSchemeMailto)
            {
                return null;
            }
            remaining = remaining[(end + 1)..].TrimStart();
            if (remaining.IsEmpty) break;
            if (remaining[0] != ',') return null;
            remaining = remaining[1..].TrimStart();
            if (remaining.IsEmpty) return null;
        }
        return endpoint;
    }
}
