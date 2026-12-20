using Microsoft.AspNetCore.Http.Features;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Feeds;

public sealed record FeedSourceKind(string Id, string Label)
{
    public static FeedSourceKind Feed { get; } = new("feed", "Feed");
    public static FeedSourceKind Opml { get; } = new("opml", "OPML list");
}

/// <summary>One owner's followed feed or list, with the features its provider and saved access allow.</summary>
public interface IFeedSource : IFeatureHost
{
    Guid Id { get; }
    FeedSourceKind Kind { get; }
    Uri Url { get; }
    string Title { get; }
}

public interface IFeedSourceResolver
{
    /// <summary>Resolves the current user's source, or returns null if they do not follow it.</summary>
    Task<IFeedSource?> GetAsync(Guid id, CancellationToken ct);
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

public interface IFeedProvider
{
    FeedSourceKind Kind { get; }
    IReadOnlyCollection<Type> SupportedFeatures { get; }
    bool CanRead(FeedBinding binding);
    void BindFeatures(FeedBinding binding, IFeatureCollection features);
}

/// <summary>
/// The platform binds transport to this owner, URL and current credential. A null source ID is an unsaved preview;
/// previews must not read or write stored provider state.
/// </summary>
public sealed record FeedBinding(Guid OwnerId, Guid? SourceId, FeedSourceKind Kind, Uri Url, Guid CredentialRevision,
    bool CredentialRequired, IFeedCredential? Credential, Func<FeedValidators?, CancellationToken, Task<FeedResponse>> FetchAsync)
{
    public override string ToString() => $"{nameof(FeedBinding)} {{ {Kind.Label} }}";
}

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
