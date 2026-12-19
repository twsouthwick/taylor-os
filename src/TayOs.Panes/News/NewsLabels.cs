using TayOs.Components.Panes.Layout;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

/// <summary>User-facing text for News states, shared by the pane's components.</summary>
public static class NewsLabels
{
    public static string Preference(NewsPreference preference) =>
        $"{(preference.Weight == NewsPreferenceWeight.Boost ? "Boosted" : "Muted")} "
        + (preference.Kind == NewsPreferenceKind.Topic ? $"topic “{preference.Value}”" : $"source {preference.Value}");

    public static string FeedStatus(NewsSubscriptionView feed) =>
        feed.FeedSignInRequired ? "Sign-in required" : feed.IsPaused ? "Paused" : "Active";

    public static StatusTone FeedTone(NewsSubscriptionView feed) =>
        feed.FeedSignInRequired ? StatusTone.Warning : feed.IsPaused ? StatusTone.Neutral : StatusTone.Success;

    public static StatusTone ArticleTone(NewsDigestEntry entry) => entry.ArticleStatus switch
    {
        ArticleAvailability.FullArticle => StatusTone.Success,
        ArticleAvailability.SignInRequired => StatusTone.Warning,
        _ => StatusTone.Neutral,
    };

    public static string RefreshTime(NewsSubscriptionView feed) =>
        feed.LastSuccessfulRefreshAtUtc?.ToUniversalTime().ToString("u") ?? "Never";

    public static string AccessLabel(NewsCredentialUse use, NewsCredentialView? access) => access is null
        ? use == NewsCredentialUse.Feed ? "Feed: no credentials saved." : "Articles: excerpts only."
        : $"{(use == NewsCredentialUse.Feed ? "Feed" : "Article")} access to {access.Origin}: "
            + (access.Status == NewsCredentialStatus.SignInRequired ? "Sign-in required" : access.Status.ToString());

    public static string PublisherStatus(NewsPublisherView publisher) => publisher.Status switch
    {
        NewsCredentialStatus.Connected => "Signed in. Full articles are read with your session.",
        NewsCredentialStatus.SignInRequired => "Sign-in required. Your session expired or no longer has access; the digest uses excerpts.",
        NewsCredentialStatus.Revoked => "Signed out. The digest uses excerpts.",
        _ => "Not signed in. The digest uses excerpts."
    };

    public static string SignInLabel(NewsPublisherView publisher) => publisher.Status switch
    {
        NewsCredentialStatus.SignInRequired => $"Reconnect {publisher.Name}",
        NewsCredentialStatus.Connected => "Sign in again",
        _ => $"Sign in to {publisher.Name}"
    };
}
