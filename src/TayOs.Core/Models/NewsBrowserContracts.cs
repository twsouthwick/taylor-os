namespace TayOs.Services.News;

/// <summary>A cookie captured from a publisher sign-in. <see cref="ToString"/> never includes the value.</summary>
public sealed record NewsPublisherCookie(string Name, string Value, string Domain, string Path,
    DateTimeOffset? ExpiresAtUtc, bool Secure, bool HttpOnly)
{
    public const int MaxCookies = 64;
    public const int MaxNameAndValueLength = 4096;

    public override string ToString() => $"{nameof(NewsPublisherCookie)} {Name} for {Domain}{Path}";

    /// <summary>RFC 6265 domain matching. A leading dot marks a domain cookie; otherwise the cookie is host-only.</summary>
    public bool DomainMatches(string host)
    {
        host = host.TrimEnd('.').ToLowerInvariant();
        var domain = Domain.TrimEnd('.').ToLowerInvariant();
        if (!domain.StartsWith('.'))
        {
            return host == domain;
        }
        domain = domain[1..];
        return domain.Length != 0 && (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal));
    }

    public bool PathMatches(string requestPath)
    {
        var path = string.IsNullOrEmpty(Path) ? "/" : Path;
        return requestPath == path || (requestPath.StartsWith(path, StringComparison.Ordinal)
            && (path.EndsWith('/') || requestPath[path.Length] == '/'));
    }

    public bool IsExpired(DateTimeOffset now) => ExpiresAtUtc is { } expires && expires <= now;

    /// <summary>A cookie this app can store and replay: a valid name and value, scoped to the host, within size limits.</summary>
    public bool IsValidFor(string host) =>
        Name.Length != 0 && Name.Length + Value.Length <= MaxNameAndValueLength && DomainMatches(host)
        && Name.All(c => c > 0x20 && c < 0x7f && "()<>@,;:\\\"/[]?={}".IndexOf(c) < 0)
        && Value.All(c => c >= 0x21 && c < 0x7f && c is not ('"' or ',' or ';' or '\\'))
        && (string.IsNullOrEmpty(Path) || Path.StartsWith('/'));
}

/// <summary>Starts an interactive sign-in window in the browser worker.</summary>
/// <param name="SignInUrl">The publisher's HTTPS sign-in page.</param>
/// <param name="NavigationOrigins">The only HTTPS origins top-level pages may navigate to, including the publisher's.</param>
/// <param name="CookieHost">The publisher host whose cookies are returned when sign-in finishes.</param>
public sealed record NewsBrowserSignInRequest(string SignInUrl, string[] NavigationOrigins, string CookieHost);

public sealed record NewsBrowserSignInStarted(string AttemptId);

public sealed record NewsBrowserSignInResult(NewsPublisherCookie[] Cookies);
