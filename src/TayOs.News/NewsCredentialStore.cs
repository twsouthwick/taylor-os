using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace TayOs.News;

internal interface INewsFetchCredentials
{
    Task<NewsCredentialInput?> ReadForFetchAsync(Guid subscription, Guid revision,
        NewsCredentialUse use, string origin, CancellationToken ct);
    Task<bool> IsCurrentAsync(Guid subscription, Guid revision, NewsCredentialUse use, string origin, CancellationToken ct);
}

internal sealed class NewsCredentialStore(ITayOsUser user, IDataProtectionProvider protection,
    IOwnerChangePublisher? changes = null) : INewsFetchCredentials, INewsCredentialReader
{
    internal const string SignInReason = "Sign-in required. Reconnect this source to resume fetching.";
    internal const string RevokedReason = "Access revoked. Reconnect this source to resume fetching.";
    internal const string ExpiredExcerptReason = "The saved credentials for this source stopped working, so News shows the feed excerpt.";
    internal const string RevokedExcerptReason = "The saved credentials for this source were revoked, so News shows the feed excerpt.";

    public Task<IReadOnlyList<NewsCredentialView>> ListAsync(CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync<IReadOnlyList<NewsCredentialView>>(async () =>
        {
            await using var db = await user.Data.CreateDbContextAsync(ct);
            return await db.NewsCredentials.Select(row => new NewsCredentialView(
                row.SubscriptionId, row.Use, row.Origin, row.Status, row.AllowRemoteArticleText)).ToListAsync(ct);
        });

    public async Task<bool> SaveAsync(Guid? subscription, Uri? newFeed, NewsCredentialUse use, string origin,
        NewsCredentialInput input, CancellationToken ct) =>
        await SaveSubscriptionAsync(subscription, newFeed, use, origin, input, ct) is not null;

    internal Task<Guid?> SaveSubscriptionAsync(Guid? subscription, Uri? newFeed, NewsCredentialUse use, string origin,
        NewsCredentialInput input, CancellationToken ct) => ChangeAsync<Guid?>(async db =>
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var target) || target.Scheme != Uri.UriSchemeHttps
            || target.UserInfo.Length != 0 || target.GetLeftPart(UriPartial.Authority) != origin)
        {
            return null;
        }
        NewsSubscription? feed;
        if (newFeed is not null)
        {
            if (use != NewsCredentialUse.Feed || newFeed.GetLeftPart(UriPartial.Authority) != origin
                || newFeed.Query.Length != 0 || newFeed.Fragment.Length != 0
                || await db.NewsSubscriptions.AnyAsync(row => row.FeedUrl == newFeed.AbsoluteUri, ct))
            {
                return null;
            }
            feed = new NewsSubscription { FeedUrl = newFeed.AbsoluteUri, Title = newFeed.IdnHost };
            db.NewsSubscriptions.Add(feed);
        }
        else
        {
            feed = await NewsLocalFeeds.WebSubscriptions(db).SingleOrDefaultAsync(row => row.Id == subscription, ct);
            if (feed is null)
            {
                return null;
            }
            if (use == NewsCredentialUse.Feed && !string.Equals(
                new Uri(feed.FeedUrl).GetLeftPart(UriPartial.Authority), origin, StringComparison.Ordinal))
            {
                return null;
            }
        }

        var credential = await Find(db, feed.Id, use).SingleOrDefaultAsync(ct);
        if (credential is not null && credential.Origin != origin)
        {
            return null;
        }
        if (credential is null)
        {
            credential = new NewsCredential { SubscriptionId = feed.Id, Use = use, Origin = origin };
            db.NewsCredentials.Add(credential);
        }
        credential.ProtectedCredential = Protector(feed.Id, use, origin)
            .Protect(JsonSerializer.SerializeToUtf8Bytes(input));
        credential.Status = NewsCredentialStatus.Connected;
        credential.AllowRemoteArticleText = false;
        feed.CredentialRevision = Guid.NewGuid();
        if (use == NewsCredentialUse.Feed)
        {
            feed.FeedSignInRequired = false;
            feed.RefreshError = null;
            feed.RefreshErrorIsTransient = false;
        }
        await ResetArticlesAsync(db, feed.Id, use == NewsCredentialUse.Feed ? null : origin, null, ct);
        return feed.Id;
    }, id => id is not null, ct);

    public Task<bool> RevokeAsync(Guid subscription, NewsCredentialUse use, CancellationToken ct) =>
        ChangeAsync(async db =>
        {
            var feed = await db.NewsSubscriptions.SingleOrDefaultAsync(row => row.Id == subscription, ct);
            var credential = await Find(db, subscription, use).SingleOrDefaultAsync(ct);
            if (feed is null || credential is null || credential.Status == NewsCredentialStatus.Revoked)
            {
                return false;
            }
            credential.ProtectedCredential = null;
            credential.Status = NewsCredentialStatus.Revoked;
            credential.AllowRemoteArticleText = false;
            feed.CredentialRevision = Guid.NewGuid();
            if (use == NewsCredentialUse.Feed)
            {
                feed.FeedSignInRequired = true;
                feed.RefreshError = RevokedReason;
                feed.RefreshErrorIsTransient = false;
            }
            await ResetArticlesAsync(db, subscription, use == NewsCredentialUse.Feed ? null : credential.Origin,
                RevokedExcerptReason, ct);
            return true;
        }, ct);

    public Task<bool> SetConsentAsync(Guid subscription, string origin, bool allow, CancellationToken ct) =>
        ChangeAsync(async db =>
        {
            var credential = await Find(db, subscription, NewsCredentialUse.Article)
                .SingleOrDefaultAsync(row => row.Origin == origin && row.Status == NewsCredentialStatus.Connected, ct);
            if (credential is null)
            {
                return false;
            }
            credential.AllowRemoteArticleText = allow;
            return true;
        }, ct);

    public async Task<NewsCredentialInput?> ReadForFetchAsync(Guid subscription, Guid revision,
        NewsCredentialUse use, string origin, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var ciphertext = await Active(db, subscription, revision, use, origin)
            .Select(row => row.ProtectedCredential).SingleOrDefaultAsync(ct);
        return ciphertext is null ? null : Unprotect(subscription, use, origin, ciphertext);
    }

    private NewsCredentialInput? Unprotect(Guid subscription, NewsCredentialUse use, string origin, byte[] ciphertext)
    {
        try
        {
            return JsonSerializer.Deserialize<NewsCredentialInput>(Protector(subscription, use, origin).Unprotect(ciphertext));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null; // The fetch worker treats an unreadable grant as sign-in required.
        }
    }

    /// <summary>
    /// Reads the connected feed credentials of these sources in one query. A credential that isn't connected for the
    /// source's current revision and origin, or can't be read, is left out, so the source needs sign-in.
    /// </summary>
    internal async Task<Dictionary<Guid, NewsCredentialInput>> ReadFeedCredentialsAsync(
        IReadOnlyCollection<(Guid Subscription, Guid Revision, string Origin)> sources, CancellationToken ct)
    {
        var ids = sources.Select(source => source.Subscription).ToArray();
        await using var db = await user.Data.CreateDbContextAsync(ct);
        var rows = await db.NewsCredentials.Where(row => ids.Contains(row.SubscriptionId) && row.Use == NewsCredentialUse.Feed
                && row.Status == NewsCredentialStatus.Connected && row.ProtectedCredential != null)
            .Join(db.Set<NewsSubscription>().Where(feed => !feed.IsPaused && !feed.FeedSignInRequired),
                row => row.SubscriptionId, feed => feed.Id,
                (row, feed) => new { row.SubscriptionId, row.Origin, row.ProtectedCredential, feed.CredentialRevision })
            .ToListAsync(ct);
        var expected = sources.ToDictionary(source => source.Subscription);
        var inputs = new Dictionary<Guid, NewsCredentialInput>();
        foreach (var row in rows)
        {
            if (expected.TryGetValue(row.SubscriptionId, out var source) && source.Revision == row.CredentialRevision
                && source.Origin == row.Origin && Unprotect(row.SubscriptionId, NewsCredentialUse.Feed, row.Origin,
                    row.ProtectedCredential!) is { } input)
            {
                inputs[row.SubscriptionId] = input;
            }
        }
        return inputs;
    }

    public async Task<bool> IsCurrentAsync(Guid subscription, Guid revision, NewsCredentialUse use, string origin, CancellationToken ct)
    {
        await using var db = await user.Data.CreateDbContextAsync(ct);
        return await Active(db, subscription, revision, use, origin).AnyAsync(ct);
    }

    private static IQueryable<NewsCredential> Active(TayOsDbContextBase db, Guid subscription, Guid revision,
        NewsCredentialUse use, string origin) => Find(db, subscription, use).Where(row => row.Origin == origin
            && row.Status == NewsCredentialStatus.Connected && row.ProtectedCredential != null
            && db.Set<NewsSubscription>().Any(feed => feed.Id == subscription && feed.CredentialRevision == revision
                && !feed.IsPaused && !feed.FeedSignInRequired));

    internal static async Task ExpireAsync(TayOsDbContextBase db, Guid subscription, NewsCredentialUse use,
        string? origin, CancellationToken ct)
    {
        await Find(db, subscription, use)
            .Where(row => row.Status == NewsCredentialStatus.Connected && row.Origin == origin)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, NewsCredentialStatus.SignInRequired)
                .SetProperty(row => row.ProtectedCredential, (byte[]?)null)
                .SetProperty(row => row.AllowRemoteArticleText, false), ct);
        await ResetArticlesAsync(db, subscription, use == NewsCredentialUse.Feed ? null : origin, ExpiredExcerptReason, ct);
    }

    /// <summary>
    /// Clears read articles so they are read again, or, with a reason, returns them to the feed excerpt.
    /// </summary>
    internal static Task<int> ResetArticlesAsync(TayOsDbContextBase db, Guid subscription, string? origin,
        string? reason, CancellationToken ct)
    {
        var entries = db.NewsEntries.Where(row => row.SubscriptionId == subscription);
        if (origin is not null)
        {
            entries = entries.Where(row => row.ArticleCredentialOrigin == origin || row.Url!.StartsWith(origin + "/"));
        }
        return entries.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.ArticleStatus, row => reason == null ? null
                : row.Excerpt != null ? ArticleAvailability.FeedExcerptOnly : ArticleAvailability.Unavailable)
            .SetProperty(row => row.ArticleReason, reason)
            .SetProperty(row => row.ArticleText, (string?)null)
            .SetProperty(row => row.ArticleTitle, (string?)null)
            .SetProperty(row => row.ArticleAuthor, (string?)null)
            .SetProperty(row => row.ArticlePublishedAtUtc, (DateTimeOffset?)null)
            .SetProperty(row => row.ArticleRetryAtUtc, (DateTimeOffset?)null), ct);
    }

    private IDataProtector Protector(Guid subscription, NewsCredentialUse use, string origin) =>
        protection.CreateProtector("TaylorOS.NewsCredential.v1", user.Id.ToString("N"), subscription.ToString("N"), use.ToString(), origin);

    private static IQueryable<NewsCredential> Find(TayOsDbContextBase db, Guid subscription, NewsCredentialUse use) =>
        db.NewsCredentials.Where(row => row.SubscriptionId == subscription && row.Use == use);

    private Task<bool> ChangeAsync(Func<TayOsDbContextBase, Task<bool>> change, CancellationToken ct) =>
        ChangeAsync(change, changed => changed, ct);

    private Task<T> ChangeAsync<T>(Func<TayOsDbContextBase, Task<T>> change, Func<T, bool> changed, CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await user.Data.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.LockUserAsync(ct);
            var result = await change(db);
            if (!changed(result))
                return result;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            changes?.Publish(db.RequiredOwnerId, ChangeTopic.FeedSources);
            return result;
        });
}
