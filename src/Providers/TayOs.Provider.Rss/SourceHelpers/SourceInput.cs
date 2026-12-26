using System.Diagnostics.CodeAnalysis;

namespace TayOs.Provider.Rss;

/// <summary>Shared parsing for the site helpers, which map owner input to feed addresses without a lookup request.</summary>
internal static class SourceInput
{
    /// <summary>
    /// Reads input that looks like a link: anything with a scheme, or <c>host.tld/path</c>, which is read as HTTPS.
    /// Returns false for other input, such as a bare name or handle. A link must use HTTPS on the default port and
    /// carry no user name or password; otherwise <paramref name="failure"/> says what to change.
    /// </summary>
    public static bool TryReadLink(string input, out Uri? url, out string? failure)
    {
        url = null;
        failure = null;
        if (!input.Contains("://", StringComparison.Ordinal))
        {
            var slash = input.IndexOf('/');
            if (slash <= 0 || !input[..slash].Contains('.') || input.Contains('@') && input.IndexOf('@') < slash)
            {
                return false;
            }
            input = "https://" + input;
        }

        if (!Uri.TryCreate(input, UriKind.Absolute, out var parsed) || string.IsNullOrEmpty(parsed.Host))
        {
            failure = "That link isn't valid. Copy the page's address from your browser and paste it here.";
        }
        else if (parsed.Scheme != Uri.UriSchemeHttps)
        {
            failure = "Use an https:// link.";
        }
        else if (parsed.UserInfo.Length != 0)
        {
            failure = "Remove the user name and password from the link.";
        }
        else if (!parsed.IsDefaultPort)
        {
            failure = "Remove the port number from the link.";
        }
        else
        {
            url = parsed;
        }
        return true;
    }

    /// <summary>The link's host in lower case, without a trailing dot.</summary>
    public static string Host(Uri url) => url.IdnHost.TrimEnd('.').ToLowerInvariant();

    /// <summary>The link's unescaped, non-empty path segments.</summary>
    public static string[] Segments(Uri url) =>
        [.. url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString)];

    /// <summary>
    /// True when <paramref name="value"/> is a public DNS name with at least two labels, made of letters, digits and
    /// hyphens, whose last label starts with a letter. IP addresses and single-label names are rejected.
    /// </summary>
    public static bool IsDomainName(string value, [NotNullWhen(true)] out string? domain)
    {
        domain = null;
        value = value.TrimEnd('.');
        if (value.Length is 0 or > 253 || Uri.CheckHostName(value) != UriHostNameType.Dns)
        {
            return false;
        }

        string ascii;
        try
        {
            ascii = new System.Globalization.IdnMapping().GetAscii(value).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return false;
        }

        var labels = ascii.Split('.');
        if (labels.Length < 2 || labels.Any(label => label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')
            || !label.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')) || !char.IsAsciiLetter(labels[^1][0]))
        {
            return false;
        }
        domain = ascii;
        return true;
    }
}
