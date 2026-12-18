using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace TayOs.Services.News;

/// <summary>One entry on the supported-publisher list, from the <c>News:Publishers</c> configuration section.</summary>
internal sealed class NewsPublisherOptions
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The exact HTTPS origin that serves the publisher's articles.</summary>
    public string Origin { get; set; } = "";
    /// <summary>The HTTPS page where the owner starts signing in. Must be on <see cref="Origin"/> or a navigation origin.</summary>
    public string? SignInUrl { get; set; }
    /// <summary>Other HTTPS origins the sign-in window may navigate to, such as the publisher's identity provider.</summary>
    public List<string> NavigationOrigins { get; set; } = [];
    /// <summary>The publisher's authorized API. When set, the owner uses article credentials instead of browser sign-in.</summary>
    public string? AuthorizedApiUrl { get; set; }
}

internal sealed class NewsPublishersOptions
{
    public List<NewsPublisherOptions> Publishers { get; set; } = [];
}

internal sealed record NewsPublisher(string Id, string Name, string Origin, string? SignInUrl,
    IReadOnlyList<string> NavigationOrigins, string? AuthorizedApiUrl)
{
    internal bool UsesBrowserSignIn => AuthorizedApiUrl is null && SignInUrl is not null;
}

/// <summary>
/// The supported-publisher list. It is empty unless configured: no publisher is built in or advertised as validated.
/// Publishers that aren't listed stay excerpt-only.
/// </summary>
internal sealed partial class NewsPublisherCatalog
{
    private readonly Dictionary<string, NewsPublisher> _byId;
    private readonly Dictionary<string, NewsPublisher> _byOrigin;

    public NewsPublisherCatalog(IOptions<NewsPublishersOptions> options)
    {
        var publishers = options.Value.Publishers.Select(Parse).ToArray();
        _byId = publishers.ToDictionary(publisher => publisher.Id, StringComparer.Ordinal);
        _byOrigin = publishers.ToDictionary(publisher => publisher.Origin, StringComparer.Ordinal);
        All = publishers;
    }

    internal IReadOnlyList<NewsPublisher> All { get; }

    internal NewsPublisher? Find(string id) => _byId.GetValueOrDefault(id);

    internal NewsPublisher? FindForUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? _byOrigin.GetValueOrDefault(uri.GetLeftPart(UriPartial.Authority)) : null;

    /// <summary>Binds the host configuration for the supported-publisher list and the browser worker.</summary>
    internal static void AddNewsPublishers(IServiceCollection services)
    {
        services.AddOptions<NewsPublishersOptions>().BindConfiguration("News")
            .Validate(options => Validate(options) is null, "News:Publishers contains an invalid entry. Check ids, origins and URLs.")
            .ValidateOnStart();
        services.AddOptions<NewsBrowserOptions>().BindConfiguration("NewsBrowser");
    }

    internal static string? Validate(NewsPublishersOptions options)
    {
        try
        {
            var publishers = options.Publishers.Select(Parse).ToArray();
            if (publishers.DistinctBy(publisher => publisher.Id).Count() != publishers.Length
                || publishers.DistinctBy(publisher => publisher.Origin).Count() != publishers.Length)
            {
                return "Publisher ids and origins must be unique.";
            }
            return null;
        }
        catch (FormatException ex)
        {
            return ex.Message;
        }
    }

    private static NewsPublisher Parse(NewsPublisherOptions options)
    {
        if (!IdPattern().IsMatch(options.Id))
        {
            throw new FormatException("A publisher id must be 1-64 lowercase letters, digits or hyphens.");
        }
        if (options.Name.Trim() is not { Length: > 0 and <= 128 } name)
        {
            throw new FormatException($"Publisher {options.Id} needs a name of up to 128 characters.");
        }
        var origin = Origin(options.Origin, options.Id);
        var navigation = options.NavigationOrigins.Select(value => Origin(value, options.Id)).Prepend(origin).Distinct().ToArray();
        string? signIn = null;
        if (options.SignInUrl is { Length: > 0 } value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || !PublicDestinationPolicy.TryNormalize(uri, requireHttps: true, out var normalized)
                || !navigation.Contains(normalized.GetLeftPart(UriPartial.Authority), StringComparer.Ordinal))
            {
                throw new FormatException($"Publisher {options.Id} needs an HTTPS sign-in URL on one of its origins.");
            }
            signIn = normalized.AbsoluteUri;
        }
        string? api = null;
        if (options.AuthorizedApiUrl is { Length: > 0 } apiUrl)
        {
            api = Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri) && PublicDestinationPolicy.TryNormalize(uri, true, out var normalized)
                ? normalized.AbsoluteUri
                : throw new FormatException($"Publisher {options.Id} has an invalid authorized API URL.");
        }
        if (signIn is null && api is null)
        {
            throw new FormatException($"Publisher {options.Id} needs a sign-in URL or an authorized API URL.");
        }
        return new NewsPublisher(options.Id, name, origin, signIn, navigation, api);
    }

    private static string Origin(string value, string id) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && PublicDestinationPolicy.TryNormalize(uri, true, out var normalized)
            && normalized.GetLeftPart(UriPartial.Authority) is var origin && value.TrimEnd('/') == origin
            ? origin
            : throw new FormatException($"Publisher {id} has an invalid origin; use https://host[:port] without a path.");

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$")]
    private static partial Regex IdPattern();
}
