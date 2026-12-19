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

    /// <summary>True when the owner added this publisher at runtime; configured publishers can't be changed.</summary>
    internal bool IsCustom { get; init; }
}

/// <summary>One owner's supported publishers: the configured list plus any the owner added.</summary>
internal sealed class NewsPublisherSet
{
    private readonly Dictionary<string, NewsPublisher> _byId;
    private readonly Dictionary<string, NewsPublisher> _byOrigin;

    internal NewsPublisherSet(IReadOnlyList<NewsPublisher> publishers)
    {
        _byId = publishers.ToDictionary(publisher => publisher.Id, StringComparer.Ordinal);
        _byOrigin = publishers.ToDictionary(publisher => publisher.Origin, StringComparer.Ordinal);
        All = publishers;
    }

    internal IReadOnlyList<NewsPublisher> All { get; }

    internal NewsPublisher? Find(string id) => _byId.GetValueOrDefault(id);

    internal NewsPublisher? FindForUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? _byOrigin.GetValueOrDefault(uri.GetLeftPart(UriPartial.Authority)) : null;

    internal bool ContainsOrigin(string origin) => _byOrigin.ContainsKey(origin);
}

/// <summary>
/// The supported-publisher list. It is empty unless configured or added by the owner: no publisher is built in or
/// advertised as validated. Publishers that aren't listed stay excerpt-only. Configured <c>News:Publishers</c> entries
/// apply to every owner and can't be changed at runtime; owner-added entries pass the same validation.
/// </summary>
internal sealed partial class NewsPublisherCatalog
{
    /// <summary>
    /// The browser worker accepts at most eight sign-in origins per request, and that includes the publisher's own
    /// origin, so an owner-added publisher can list seven others.
    /// </summary>
    internal const int MaxNavigationOrigins = 7;

    private readonly INewsPublisherEntries? _entries;

    public NewsPublisherCatalog(IOptions<NewsPublishersOptions> options, INewsPublisherEntries? entries = null)
    {
        Configured = new NewsPublisherSet(options.Value.Publishers.Select(publisher => Parse(publisher)).ToArray());
        _entries = entries;
    }

    /// <summary>The configured publishers, shared by every owner.</summary>
    internal NewsPublisherSet Configured { get; }

    internal IReadOnlyList<NewsPublisher> All => Configured.All;

    internal NewsPublisher? Find(string id) => Configured.Find(id);

    internal NewsPublisher? FindForUrl(string? url) => Configured.FindForUrl(url);

    /// <summary>
    /// The owner's supported publishers. Owner-added entries are revalidated on every read. Any that are no longer
    /// valid or that a configured publisher now covers are removed, which deletes their saved session and consent and
    /// returns their articles to the feed excerpt, so nothing outlives the controls that manage it.
    /// </summary>
    internal async Task<NewsPublisherSet> ForOwnerAsync(Guid owner, CancellationToken ct)
    {
        if (_entries is null)
        {
            return Configured;
        }
        var added = new List<NewsPublisher>();
        foreach (var entry in await _entries.ListAsync(owner, ct))
        {
            if (Configured.Find(entry.Id) is not null || TryParse(entry) is not { } publisher
                || Configured.ContainsOrigin(publisher.Origin) || added.Any(other => other.Origin == publisher.Origin))
            {
                await _entries.RemoveAsync(owner, entry.Id, ct);
                continue;
            }
            added.Add(publisher);
        }
        return added.Count == 0 ? Configured : new NewsPublisherSet([.. Configured.All, .. added]);
    }

    /// <summary>
    /// Validates an owner-added publisher with the same rules as configured ones. Owner-added publishers always use
    /// browser sign-in, so they need a sign-in URL.
    /// </summary>
    /// <exception cref="FormatException">The entry is invalid; the message says why.</exception>
    internal static NewsPublisherEntry ValidateEntry(string id, NewsPublisherInput input)
    {
        if (string.IsNullOrWhiteSpace(input.SignInUrl))
        {
            throw new FormatException("Enter the HTTPS page where you start signing in to this publisher.");
        }
        var origins = input.NavigationOrigins.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).ToList();
        var publisher = Parse(new NewsPublisherOptions
        {
            Id = id, Name = input.Name ?? "", Origin = input.Origin?.Trim() ?? "", SignInUrl = input.SignInUrl.Trim(),
            NavigationOrigins = origins
        }, "This publisher");
        if (publisher.NavigationOrigins.Count > MaxNavigationOrigins + 1)
        {
            throw new FormatException($"A publisher can allow up to {MaxNavigationOrigins} other sign-in origins.");
        }
        return new NewsPublisherEntry(publisher.Id, publisher.Name, publisher.Origin, publisher.SignInUrl!,
            [.. publisher.NavigationOrigins.Skip(1)]);
    }

    /// <summary>A new id for an owner-added publisher.</summary>
    internal static string NewId() => "custom-" + Guid.NewGuid().ToString("N");

    private static NewsPublisher? TryParse(NewsPublisherEntry entry)
    {
        try
        {
            var valid = ValidateEntry(entry.Id, new NewsPublisherInput(entry.Name, entry.Origin, entry.SignInUrl, entry.NavigationOrigins));
            return new NewsPublisher(valid.Id, valid.Name, valid.Origin, valid.SignInUrl, [valid.Origin, .. valid.NavigationOrigins], null)
            {
                IsCustom = true
            };
        }
        catch (FormatException)
        {
            return null;
        }
    }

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
            var publishers = options.Publishers.Select(publisher => Parse(publisher)).ToArray();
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

    private static NewsPublisher Parse(NewsPublisherOptions options, string? label = null)
    {
        label ??= $"Publisher {options.Id}";
        if (!IdPattern().IsMatch(options.Id))
        {
            throw new FormatException("A publisher id must be 1-64 lowercase letters, digits or hyphens.");
        }
        if (options.Name.Trim() is not { Length: > 0 and <= 128 } name)
        {
            throw new FormatException($"{label} needs a name of up to 128 characters.");
        }
        var origin = Origin(options.Origin, label);
        var navigation = options.NavigationOrigins.Select(value => Origin(value, label)).Prepend(origin).Distinct().ToArray();
        string? signIn = null;
        if (options.SignInUrl is { Length: > 0 } value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || !PublicDestinationPolicy.TryNormalize(uri, requireHttps: true, out var normalized)
                || !navigation.Contains(normalized.GetLeftPart(UriPartial.Authority), StringComparer.Ordinal))
            {
                throw new FormatException($"{label} needs an HTTPS sign-in URL on its origin or one of its other sign-in origins.");
            }
            signIn = normalized.AbsoluteUri;
        }
        string? api = null;
        if (options.AuthorizedApiUrl is { Length: > 0 } apiUrl)
        {
            api = Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri) && PublicDestinationPolicy.TryNormalize(uri, true, out var normalized)
                ? normalized.AbsoluteUri
                : throw new FormatException($"{label} has an invalid authorized API URL.");
        }
        if (signIn is null && api is null)
        {
            throw new FormatException($"{label} needs a sign-in URL or an authorized API URL.");
        }
        return new NewsPublisher(options.Id, name, origin, signIn, navigation, api);
    }

    private static string Origin(string value, string label) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && PublicDestinationPolicy.TryNormalize(uri, true, out var normalized)
            && normalized.GetLeftPart(UriPartial.Authority) is var origin && value.TrimEnd('/') == origin
            ? origin
            : throw new FormatException($"{label} has an invalid origin {Quote(value)}; use a public https://host[:port] without a path.");

    private static string Quote(string value) => value.Length <= 80 ? $"'{value}'" : $"'{value[..80]}…'";

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?$")]
    private static partial Regex IdPattern();
}
