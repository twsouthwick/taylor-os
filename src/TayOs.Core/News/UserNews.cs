using TayOs.Models;

namespace TayOs.Services.News;

/// <summary>The stores and feed previews that News binds to an opened user.</summary>
public interface IUserNews
{
    INewsSubscriptionStore Subscriptions { get; }
    INewsCredentialReader Credentials { get; }
    INewsCredentialSettings CredentialSettings { get; }
    INewsFeedValidator FeedValidator { get; }
    INewsSourceHelpers SourceHelpers { get; }
    INewsGroupedDigestReader GroupedDigest { get; }
    INewsPreferenceSettings Preferences { get; }
    INewsPublisherSettings Publishers { get; }
}

/// <summary>Reads saved credential status, never the credential itself.</summary>
public interface INewsCredentialReader
{
    Task<IReadOnlyList<NewsCredentialView>> ListAsync(CancellationToken ct);
}

/// <summary>Validates an unsaved feed through News's fetch policy without persisting it.</summary>
public interface INewsFeedValidator
{
    Task<ValidatedFeed> ValidateFeedAsync(string url, CancellationToken ct);
}

public static class UserNewsExtensions
{
    extension(ITayOsUser user)
    {
        public IUserNews News => user.Features.Get<IUserNews>()
            ?? throw new InvalidOperationException("News isn't available for this user.");
    }
}
