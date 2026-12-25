using TayOs.Services;

namespace TayOs.Feeds;

/// <summary>
/// Turns owner input for a site, such as a short name or a page URL, into candidate feed addresses. News lists
/// registered helpers in its add-source UI and sends the chosen candidate through its usual feed preview and follow
/// flow. Register one with <c>AddFeedSourceHelper&lt;T&gt;()</c>; registration order is display order.
/// </summary>
public interface IFeedSourceHelper
{
    /// <summary>The integration that owns this helper, if it is not a module-owned helper.</summary>
    IntegrationProvider? Provider => null;

    /// <summary>A stable ID, unique across helpers. A later helper with the same ID is ignored.</summary>
    string Id { get; }

    /// <summary>The name the owner chooses the helper by.</summary>
    string Title { get; }

    /// <summary>The label of the input box, which says what to enter.</summary>
    string Prompt { get; }

    /// <summary>An example input shown in the empty input box.</summary>
    string? Placeholder { get; }

    /// <summary>
    /// Resolves trimmed owner input to candidate feeds, or a failure the owner can act on. Read any page through
    /// <paramref name="pages"/>, never a raw HTTP client. A <see cref="Services.News.FeedInputException"/> is shown to
    /// the owner as a failure.
    /// </summary>
    Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct);
}

/// <summary>Reads one public page for a source helper under News's outbound policy.</summary>
public interface IFeedSourcePageReader
{
    /// <summary>
    /// Reads a public HTTP or HTTPS page with the same SSRF, robots, size and timeout rules as a feed fetch.
    /// </summary>
    /// <exception cref="Services.News.FeedInputException">The address is blocked, or the page couldn't be read.</exception>
    Task<FeedSourcePage> ReadAsync(Uri url, CancellationToken ct);
}

/// <param name="Url">The address the page was read from, after redirects.</param>
/// <param name="Text">The page decoded by its byte order mark, its declared charset or UTF-8, in that order.</param>
public sealed record FeedSourcePage(Uri Url, string? MediaType, string Text);

/// <summary>A feed address a helper found, with the label the owner chooses it by.</summary>
public sealed record FeedSourceCandidate(Uri Url, string Label);

/// <summary>The candidates a helper found, or a failure message the owner can act on.</summary>
public sealed record FeedSourceResolution
{
    private FeedSourceResolution(IReadOnlyList<FeedSourceCandidate> candidates, string? failure)
    {
        Candidates = candidates;
        Failure = failure;
    }

    public IReadOnlyList<FeedSourceCandidate> Candidates { get; }

    public string? Failure { get; }

    /// <summary>The input resolved to these candidates. None means no feed was found.</summary>
    public static FeedSourceResolution Found(params IEnumerable<FeedSourceCandidate> candidates) => new([.. candidates], null);

    /// <summary>The input couldn't be resolved. Say what the owner can change.</summary>
    public static FeedSourceResolution Failed(string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        return new([], message);
    }
}
