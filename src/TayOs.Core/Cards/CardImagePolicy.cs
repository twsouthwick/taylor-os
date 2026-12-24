using System.Collections.Immutable;

namespace TayOs.Cards;

/// <summary>
/// Decides whether and where the server may fetch a card image, so a card can't load tracking pixels from arbitrary
/// hosts. Only sources whose host is on the allow list are eligible; they're fetched through the proxy when one is
/// configured and directly otherwise. A proxy never makes an unlisted source eligible. The browser only ever loads the
/// cached copy from <see cref="ICardImageStore"/>.
/// </summary>
public sealed class CardImagePolicy
{
    private readonly ImmutableHashSet<string> _hosts;
    private readonly ImmutableArray<string> _suffixes;
    private readonly Uri? _proxy;

    /// <summary>Loads no images; every card image shows its alt text.</summary>
    public static CardImagePolicy BlockAll { get; } = new([]);

    /// <param name="allowedHosts">Host names such as <c>images.example.com</c>, or <c>*.example.com</c> for its subdomains.</param>
    /// <param name="proxy">An <c>https</c> endpoint that receives each approved source as its <c>url</c> query parameter.</param>
    public CardImagePolicy(IEnumerable<string> allowedHosts, Uri? proxy = null)
    {
        ArgumentNullException.ThrowIfNull(allowedHosts);
        var hosts = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        var suffixes = ImmutableArray.CreateBuilder<string>();
        foreach (var entry in allowedHosts)
        {
            var wildcard = entry?.StartsWith("*.", StringComparison.Ordinal) == true;
            var host = Normalize(wildcard ? entry![2..] : entry)
                ?? throw new ArgumentException($"'{entry}' isn't a valid image host.", nameof(allowedHosts));
            if (wildcard)
                suffixes.Add("." + host);
            else
                hosts.Add(host);
        }

        if (proxy is not null && (!CardActionRules.IsAllowedUrl(proxy) || proxy.Fragment.Length > 0))
            throw new ArgumentException("The image proxy must be an absolute https URL without credentials or a fragment.", nameof(proxy));

        (_hosts, _suffixes, _proxy) = (hosts.ToImmutable(), suffixes.ToImmutable(), proxy);
    }

    /// <summary>The configured image proxy, if any.</summary>
    public Uri? Proxy => _proxy;

    /// <summary>The address to load <paramref name="source"/> from, or <see langword="null"/> when it's blocked.</summary>
    public Uri? Resolve(Uri source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!CardActionRules.IsAllowedUrl(source))
            return null;

        var host = source.IdnHost.ToLowerInvariant();
        if (!_hosts.Contains(host) && !_suffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal)))
            return null;

        if (_proxy is null)
            return source;

        var separator = _proxy.Query.Length > 1 ? "&" : _proxy.Query.Length == 1 ? "" : "?";
        return new Uri(_proxy.AbsoluteUri + separator + "url=" + Uri.EscapeDataString(source.AbsoluteUri));
    }

    private static string? Normalize(string? host) =>
        !string.IsNullOrWhiteSpace(host) && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4
            && Uri.TryCreate("https://" + host, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.IdnHost.ToLowerInvariant()
            : null;
}
