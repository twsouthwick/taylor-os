using System.Collections.Immutable;
using TayOs.Services;

namespace TayOs.Cards;

/// <summary>
/// Allows only configured HTTPS image sources. The server must also check the resolved addresses when it connects.
/// </summary>
public sealed class CardImagePolicy
{
    private readonly ImmutableHashSet<string> _hosts;
    private readonly ImmutableArray<string> _suffixes;

    /// <param name="allowedHosts">Host names such as <c>images.example.com</c>, or <c>*.example.com</c> for its subdomains.</param>
    public CardImagePolicy(IEnumerable<string> allowedHosts)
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

        (_hosts, _suffixes) = (hosts.ToImmutable(), suffixes.ToImmutable());
    }

    /// <summary>The normalized upstream address to fetch on the server, or <see langword="null"/> when it's blocked.</summary>
    public Uri? Resolve(Uri source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!CardActionRules.IsAllowedUrl(source) || !source.IsDefaultPort || source.IsLoopback
            || !PublicDestinationPolicy.TryNormalize(source, requireHttps: true, out var target))
            return null;

        var host = target.IdnHost.ToLowerInvariant();
        return _hosts.Contains(host) || _suffixes.Any(suffix => host.EndsWith(suffix, StringComparison.Ordinal)) ? target : null;
    }

    private static string? Normalize(string? host) =>
        !string.IsNullOrWhiteSpace(host) && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4
            && Uri.TryCreate("https://" + host, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.IdnHost.TrimEnd('.').ToLowerInvariant()
            : null;
}
