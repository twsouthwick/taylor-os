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

public sealed record FeedMetadata(string Title, string? SiteUrl);

/// <param name="Url">The subscription URL: the requested address, or its permanent-redirect target.</param>
public sealed record ValidatedFeed(string Url, FeedMetadata Metadata);

public sealed record NewsSubscriptionView(Guid Id, string FeedUrl, string Title, string? SiteUrl, string? Group,
    bool IsPaused, DateTimeOffset? LastSuccessfulRefreshAtUtc, string? RefreshError, uint Version,
    bool FeedSignInRequired = false);

public sealed record NewsDigestEntry(Guid SubscriptionId, string Key, string Title, string FeedTitle, string? Url,
    string? Excerpt, ArticleAvailability? ArticleStatus, string? ArticleReason, string? ArticleCredentialOrigin = null,
    bool FromPrivateFeed = false)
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
