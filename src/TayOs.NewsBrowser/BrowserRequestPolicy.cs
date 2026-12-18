using TayOs.Services;

namespace TayOs.NewsBrowser;

internal enum BrowserRequestDecision { Allowed, NotHttps, NotPublic, NavigationNotAllowed, MethodNotAllowed, BodyTooLarge, TooManyRequests }

/// <summary>
/// The outbound policy for every request the sign-in window makes. Requests use the same public-destination rules as
/// the News fetcher (HTTPS only here); top-level pages may only load the publisher's sign-in origins.
/// </summary>
internal sealed class BrowserRequestPolicy
{
    internal const int MaxRequests = 2_000;
    internal const int MaxRequestBodyBytes = 1024 * 1024;
    private static readonly HashSet<string> Methods = new(StringComparer.Ordinal) { "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS" };

    private readonly HashSet<string> _navigationOrigins;
    private int _requests;

    internal BrowserRequestPolicy(IEnumerable<string> navigationOrigins) =>
        _navigationOrigins = new HashSet<string>(navigationOrigins, StringComparer.Ordinal);

    internal BrowserRequestDecision Check(string url, string method, bool topLevelNavigation, int bodyLength, out Uri? target)
    {
        target = null;
        if (Interlocked.Increment(ref _requests) > MaxRequests)
        {
            return BrowserRequestDecision.TooManyRequests;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            return BrowserRequestDecision.NotHttps;
        }
        if (!PublicDestinationPolicy.TryNormalize(uri, requireHttps: true, out var normalized))
        {
            return BrowserRequestDecision.NotPublic;
        }
        if (topLevelNavigation && !_navigationOrigins.Contains(normalized.GetLeftPart(UriPartial.Authority)))
        {
            return BrowserRequestDecision.NavigationNotAllowed;
        }
        if (!Methods.Contains(method))
        {
            return BrowserRequestDecision.MethodNotAllowed;
        }
        if (bodyLength > MaxRequestBodyBytes)
        {
            return BrowserRequestDecision.BodyTooLarge;
        }
        target = normalized;
        return BrowserRequestDecision.Allowed;
    }

    /// <summary>Validates a start request: an HTTPS sign-in page on an allowed origin and a cookie host on one of them.</summary>
    internal static bool IsValid(Services.News.NewsBrowserSignInRequest request)
    {
        if (request.NavigationOrigins is not { Length: > 0 and <= 8 }
            || request.NavigationOrigins.Any(origin => PublicDestinationPolicy.HttpsOrigin(origin) != origin
                || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || !PublicDestinationPolicy.TryNormalize(uri, true, out _)))
        {
            return false;
        }
        return Uri.TryCreate(request.SignInUrl, UriKind.Absolute, out var signIn)
            && PublicDestinationPolicy.TryNormalize(signIn, requireHttps: true, out var page)
            && request.NavigationOrigins.Contains(page.GetLeftPart(UriPartial.Authority), StringComparer.Ordinal)
            && request.NavigationOrigins.Any(origin => new Uri(origin).IdnHost == request.CookieHost);
    }
}
