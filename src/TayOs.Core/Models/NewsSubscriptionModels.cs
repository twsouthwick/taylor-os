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

/// <summary>A publisher on the configured supported list, with the owner's sign-in state for it.</summary>
/// <param name="AuthorizedApiUrl">Set when the publisher offers an authorized API; use article credentials instead of browser sign-in.</param>
public sealed record NewsPublisherView(string Id, string Name, string Origin, string? AuthorizedApiUrl,
    NewsCredentialStatus? Status, bool AllowRemoteArticleText, bool SignInPending, bool SignInAvailable);

public sealed record FeedMetadata(string Title, string? SiteUrl);

/// <param name="Url">The subscription URL: the requested address, or its permanent-redirect target.</param>
public sealed record ValidatedFeed(string Url, FeedMetadata Metadata);

/// <param name="OpmlListId">Set when a followed OPML list added this feed; the list adds and removes it.</param>
public sealed record NewsSubscriptionView(Guid Id, string FeedUrl, string Title, string? SiteUrl, string? Group,
    bool IsPaused, DateTimeOffset? LastSuccessfulRefreshAtUtc, string? RefreshError, uint Version,
    bool FeedSignInRequired = false, Guid? OpmlListId = null);

/// <summary>An OPML list followed by URL. Each news refresh re-reads it and follows the feeds it lists.</summary>
public sealed record NewsOpmlListView(Guid Id, string Url, string Title, DateTimeOffset? LastSuccessfulSyncAtUtc,
    string? SyncError);

public sealed record NewsDigestEntry(Guid SubscriptionId, string Key, string Title, string FeedTitle, string? Url,
    string? Excerpt, ArticleAvailability? ArticleStatus, string? ArticleReason, string? ArticleCredentialOrigin = null,
    bool FromPrivateFeed = false, string? ArticlePublisherId = null)
{
    public string StatusLabel => ArticleStatus switch
    {
        ArticleAvailability.FullArticle => "Full article",
        ArticleAvailability.SignInRequired => "Sign-in required",
        ArticleAvailability.FeedExcerptOnly => "Feed excerpt only",
        ArticleAvailability.Unavailable => "Unavailable",
        _ => Excerpt is null ? "Unavailable" : "Feed excerpt only"
    };
}
