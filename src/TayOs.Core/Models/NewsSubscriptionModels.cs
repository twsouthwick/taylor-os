namespace TayOs.Services.News;

public enum NewsEditResult { Updated, Missing, Conflict }

public enum NewsCredentialUse { Feed, Article }
public enum NewsCredentialScheme { Basic, Bearer }
public enum NewsCredentialStatus { Connected, SignInRequired, Revoked }

public sealed record NewsCredentialView(Guid SubscriptionId, NewsCredentialUse Use, string Origin,
    NewsCredentialStatus Status, bool AllowRemoteArticleText);

public sealed record NewsCredentialInput(NewsCredentialScheme Scheme, string? Username, string Secret)
{
    public override string ToString() => nameof(NewsCredentialInput);
}

/// <summary>A publisher on the supported list. The digest uses feed excerpts for its articles unless the feed has article credentials.</summary>
/// <param name="AuthorizedApiUrl">Set when the publisher offers an authorized API; use its token as article credentials.</param>
public sealed record NewsPublisherView(string Id, string Name, string Origin, string? AuthorizedApiUrl)
{
    /// <summary>True when the owner added this publisher and can edit or remove it; configured publishers are read-only.</summary>
    public bool IsCustom { get; init; }
    public string? SignInUrl { get; init; }
    /// <summary>Other HTTPS sign-in origins, such as an identity provider, excluding <see cref="Origin"/>.</summary>
    public IReadOnlyList<string> NavigationOrigins { get; init; } = [];
}

/// <summary>A publisher the owner adds to, or edits on, their supported list.</summary>
/// <param name="NavigationOrigins">Other HTTPS sign-in origins, such as an identity provider.</param>
public sealed record NewsPublisherInput(string Name, string Origin, string SignInUrl, IReadOnlyList<string> NavigationOrigins);

public sealed record FeedMetadata(string Title, string? SiteUrl);

/// <param name="Url">The subscription URL: the requested address, or its permanent-redirect target.</param>
public sealed record ValidatedFeed(string Url, FeedMetadata Metadata);

/// <param name="OpmlListId">Set when a followed OPML list added this feed; the list adds and removes it.</param>
public sealed record NewsSubscriptionView(Guid Id, string FeedUrl, string Title, string? SiteUrl, string? Group,
    bool IsPaused, DateTimeOffset? LastSuccessfulRefreshAtUtc, string? RefreshError, uint Version,
    bool FeedSignInRequired = false, Guid? OpmlListId = null)
{
    public bool ListResumeRequired { get; init; }
}

/// <summary>An OPML list followed by URL. Each news refresh re-reads it and follows the feeds it lists.</summary>
public sealed record NewsOpmlListView(Guid Id, string Url, string Title, DateTimeOffset? LastSuccessfulSyncAtUtc,
    string? SyncError)
{
    public bool ResumeRequired { get; init; }
}

public sealed record NewsDigestEntry(Guid SubscriptionId, string Key, string Title, string FeedTitle, string? Url,
    string? Excerpt, ArticleAvailability? ArticleStatus, string? ArticleReason, string? ArticleCredentialOrigin = null,
    bool FromPrivateFeed = false)
{
    public string StatusLabel => ArticleStatus switch
    {
        ArticleAvailability.FullArticle => "Full article",
        ArticleAvailability.FeedExcerptOnly => "Feed excerpt only",
        ArticleAvailability.Unavailable => "Unavailable",
        _ => Excerpt is null ? "Unavailable" : "Feed excerpt only"
    };
}
