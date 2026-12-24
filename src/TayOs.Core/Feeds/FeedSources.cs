using Microsoft.AspNetCore.Http.Features;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Feeds;

public sealed record FeedSourceKind(string Id, string Label)
{
    public static FeedSourceKind Feed { get; } = new("feed", "Feed");
    public static FeedSourceKind Opml { get; } = new("opml", "OPML list");
}

/// <summary>
/// One owner's followed feed or list, with the features its <see cref="IFeedFeatureContext"/> links bound. Followed
/// sources are keyed entries on the user (<c>user.Feeds</c> and <c>user.Feed(id)</c>).
/// </summary>
public interface IFeedSource : IFeatureHost
{
    /// <summary>The followed source's ID, or <see cref="Guid.Empty"/> for an unsaved preview.</summary>
    Guid Id { get; }
    FeedSourceKind Kind { get; }
    Uri Url { get; }
    string Title { get; }
}

/// <summary>
/// The setup a feed source is bound with. Links registered with <c>AddFeatureProvider&lt;IFeedFeatureContext, T&gt;</c>
/// change only <c>Host.Features</c>; the source never exposes its credential or transport.
/// </summary>
public interface IFeedFeatureContext : IFeatureContext<IFeedSource>
{
    Guid OwnerId { get; }

    /// <summary>
    /// An unsaved preview, such as a URL being validated or an uploaded OPML file. Links must not read or write stored
    /// provider state for a preview.
    /// </summary>
    bool IsPreview => Host.Id == Guid.Empty;

    Guid CredentialRevision { get; }

    /// <summary>The source needs a credential. A required credential that couldn't be read is null.</summary>
    bool CredentialRequired { get; }

    IFeedCredential? Credential { get; }

    /// <summary>Fetches the source under the platform's SSRF policy, with the current credential when there is one.</summary>
    Task<FeedResponse> FetchAsync(FeedValidators? validators, CancellationToken ct);
}

public interface IFeedEntriesFeature
{
    Task<FeedRead<FeedItem, FeedMetadata>> ReadAsync(CancellationToken ct);
}

public interface IFeedListFeature
{
    Task<FeedRead<OpmlEntry, string>> ReadAsync(CancellationToken ct);
}

/// <summary>
/// A successful read. Null entries mean not modified, not an empty document. Apply the pending state update
/// only with the effects of this read, including when an unchanged response supplies newer validators.
/// </summary>
public sealed record FeedRead<TEntry, TMetadata>(Uri CanonicalUrl, IReadOnlyCollection<TEntry>? Entries,
    TMetadata? Metadata, IFeedStateUpdate? StateUpdate, bool FromInternalFeed = false) where TMetadata : class
{
    public bool NotModified => Entries is null;
}

public sealed record FeedItem(string Key, string Title, string? Url, string? Excerpt, DateTimeOffset? PublishedAtUtc);
public sealed record OpmlEntry(string? Url, string? Group);

/// <summary>An opaque provider update whose persistence is supplied by the platform's database plugin contracts.</summary>
public interface IFeedStateUpdate { }

/// <summary>Checks decoded feed data for credential reflection without exposing the credential to the parser.</summary>
public interface IFeedCredential
{
    void CheckParsedText(string text);
    void CheckParsedLink(Uri link);
}

public sealed record FeedValidators(string Url, string? ETag, DateTimeOffset? LastModified);

public sealed record FeedResponse(Uri CanonicalUrl, Uri FinalUrl, byte[] Body, string? Charset,
    FeedValidators Validators, bool NotModified = false, string? MediaType = null, bool Partial = false,
    bool Authenticated = false, bool FromInternalFeed = false);
