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
        feed.ListResumeRequired ? "List paused" : feed.FeedSignInRequired ? "Sign-in required" : feed.IsPaused ? "Paused" : "Active";

    public static StatusTone FeedTone(NewsSubscriptionView feed) =>
        feed.ListResumeRequired || feed.FeedSignInRequired ? StatusTone.Warning : feed.IsPaused ? StatusTone.Neutral : StatusTone.Success;

    internal static ConnectionAttention? FeedAttention(NewsSubscriptionView feed) =>
        feed.ListResumeRequired ? new(FeedStatus(feed), "Resume the followed list to use this feed again.")
        : feed.FeedSignInRequired ? new(FeedStatus(feed), "Update the feed sign-in to restore access.")
        : null;

    public static StatusTone ArticleTone(NewsDigestEntry entry) => entry.ArticleStatus switch
    {
        ArticleAvailability.FullArticle => StatusTone.Success,
        _ => StatusTone.Neutral,
    };

    /// <summary>Matches <see cref="NewsDigestEntry.StatusLabel"/>'s "Feed excerpt only".</summary>
    public static bool IsExcerptOnly(NewsDigestEntry entry) => entry.ArticleStatus switch
    {
        ArticleAvailability.FeedExcerptOnly => true,
        ArticleAvailability.FullArticle or ArticleAvailability.Unavailable => false,
        _ => entry.Excerpt is not null,
    };

    /// <summary>Sources that have stories and only feed excerpts for all of them.</summary>
    public static IReadOnlyDictionary<Guid, string> ExcerptOnlyFeeds(IEnumerable<NewsDigestEntry> entries) => entries
        .GroupBy(entry => entry.SubscriptionId)
        .Where(feed => feed.All(IsExcerptOnly))
        .ToDictionary(feed => feed.Key, feed => feed.First().FeedTitle);

    public static string RefreshTime(NewsSubscriptionView feed) =>
        feed.LastSuccessfulRefreshAtUtc?.ToUniversalTime().ToString("u") ?? "Never";

    public static string AccessLabel(NewsCredentialUse use, NewsCredentialView? access) => access is null
        ? use == NewsCredentialUse.Feed ? "Feed: no credentials saved." : "Articles: excerpts only."
        : $"{(use == NewsCredentialUse.Feed ? "Feed" : "Article")} access to {access.Origin}: "
            + (access.Status == NewsCredentialStatus.SignInRequired ? "Sign-in required" : access.Status.ToString());
}
