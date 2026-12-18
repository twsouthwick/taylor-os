using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services.News;

internal interface INewsFetchCredentials
{
    Task<NewsCredentialInput?> ReadForFetchAsync(Guid owner, Guid subscription, Guid revision,
        NewsCredentialUse use, string origin, CancellationToken ct);
    Task<bool> IsCurrentAsync(Guid owner, Guid subscription, Guid revision, NewsCredentialUse use, string origin, CancellationToken ct);
}

internal sealed class NewsCredentialStore(OwnerScopedDbContextFactory contexts, IDataProtectionProvider protection) : INewsFetchCredentials
{
    internal const string SignInReason = "Sign-in required. Reconnect this source to resume fetching.";
    internal const string RevokedReason = "Access revoked. Reconnect this source to resume fetching.";

    public Task<List<NewsCredentialView>> ListAsync(Guid owner, CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(owner, ct);
            return await db.NewsCredentials.Select(row => new NewsCredentialView(
                row.SubscriptionId, row.Use, row.Origin, row.Status, row.AllowRemoteArticleText)).ToListAsync(ct);
        });

    public Task<bool> SaveAsync(Guid owner, Guid? subscription, Uri? newFeed, NewsCredentialUse use, string origin,
        NewsCredentialInput input, CancellationToken ct) => ChangeAsync(owner, async db =>
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var target) || target.Scheme != Uri.UriSchemeHttps
            || target.UserInfo.Length != 0 || target.GetLeftPart(UriPartial.Authority) != origin)
        {
            return false;
        }
        NewsSubscription? feed;
        if (newFeed is not null)
        {
            if (use != NewsCredentialUse.Feed || newFeed.GetLeftPart(UriPartial.Authority) != origin
                || newFeed.Query.Length != 0 || newFeed.Fragment.Length != 0
                || await db.NewsSubscriptions.AnyAsync(row => row.FeedUrl == newFeed.AbsoluteUri, ct))
            {
                return false;
            }
            feed = new NewsSubscription { OwnerId = owner, FeedUrl = newFeed.AbsoluteUri, Title = newFeed.IdnHost };
            db.NewsSubscriptions.Add(feed);
        }
        else
        {
            feed = await db.NewsSubscriptions.SingleOrDefaultAsync(row => row.Id == subscription, ct);
            if (feed is null)
            {
                return false;
            }
            if (use == NewsCredentialUse.Feed && !string.Equals(
                new Uri(feed.FeedUrl).GetLeftPart(UriPartial.Authority), origin, StringComparison.Ordinal))
            {
                return false;
            }
        }

        var credential = await Find(db, feed.Id, use).SingleOrDefaultAsync(ct);
        if (credential is not null && credential.Origin != origin)
        {
            return false;
        }
        if (credential is null)
        {
            credential = new NewsCredential { OwnerId = owner, SubscriptionId = feed.Id, Use = use, Origin = origin };
            db.NewsCredentials.Add(credential);
        }
        credential.ProtectedCredential = Protector(owner, feed.Id, use, origin)
            .Protect(JsonSerializer.SerializeToUtf8Bytes(input));
        credential.Status = NewsCredentialStatus.Connected;
        credential.AllowRemoteArticleText = false;
        feed.CredentialRevision = Guid.NewGuid();
        if (use == NewsCredentialUse.Feed)
        {
            feed.FeedSignInRequired = false;
            feed.RefreshError = null;
            feed.RefreshErrorIsTransient = false;
            feed.DocumentHash = null;
            feed.ValidatorUrl = null;
            feed.ETag = null;
            feed.LastModified = null;
        }
        await ResetArticlesAsync(db, feed.Id, use == NewsCredentialUse.Feed ? null : origin, null, ct);
        return true;
    }, ct);

    public Task<bool> RevokeAsync(Guid owner, Guid subscription, NewsCredentialUse use, CancellationToken ct) =>
        ChangeAsync(owner, async db =>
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
                RevokedReason, ct);
            return true;
        }, ct);

    public Task<bool> SetConsentAsync(Guid owner, Guid subscription, string origin, bool allow, CancellationToken ct) =>
        ChangeAsync(owner, async db =>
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

    public async Task<NewsCredentialInput?> ReadForFetchAsync(Guid owner, Guid subscription, Guid revision,
        NewsCredentialUse use, string origin, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        var ciphertext = await Active(db, subscription, revision, use, origin)
            .Select(row => row.ProtectedCredential).SingleOrDefaultAsync(ct);
        if (ciphertext is null)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<NewsCredentialInput>(Protector(owner, subscription, use, origin).Unprotect(ciphertext));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null; // The fetch worker treats an unreadable grant as sign-in required.
        }
    }

    public async Task<bool> IsCurrentAsync(Guid owner, Guid subscription, Guid revision, NewsCredentialUse use, string origin, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        return await Active(db, subscription, revision, use, origin).AnyAsync(ct);
    }

    private static IQueryable<NewsCredential> Active(TayOsDbContext db, Guid subscription, Guid revision,
        NewsCredentialUse use, string origin) => Find(db, subscription, use).Where(row => row.Origin == origin
            && row.Status == NewsCredentialStatus.Connected && row.ProtectedCredential != null
            && db.NewsSubscriptions.Any(feed => feed.Id == subscription && feed.CredentialRevision == revision
                && !feed.IsPaused && !feed.FeedSignInRequired));

    internal static async Task ExpireAsync(TayOsDbContext db, Guid subscription, NewsCredentialUse use,
        string? origin, CancellationToken ct)
    {
        await Find(db, subscription, use)
            .Where(row => row.Status == NewsCredentialStatus.Connected && row.Origin == origin)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, NewsCredentialStatus.SignInRequired)
                .SetProperty(row => row.ProtectedCredential, (byte[]?)null)
                .SetProperty(row => row.AllowRemoteArticleText, false), ct);
        await ResetArticlesAsync(db, subscription, use == NewsCredentialUse.Feed ? null : origin, SignInReason, ct);
    }

    internal static Task<int> ResetArticlesAsync(TayOsDbContext db, Guid subscription, string? origin,
        string? reason, CancellationToken ct)
    {
        var entries = db.NewsEntries.Where(row => row.SubscriptionId == subscription);
        if (origin is not null)
        {
            entries = entries.Where(row => row.ArticlePublisherId == null
                && (row.ArticleCredentialOrigin == origin || row.Url!.StartsWith(origin + "/")));
        }
        return entries.ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.ArticleStatus, reason == null ? (ArticleAvailability?)null : ArticleAvailability.SignInRequired)
            .SetProperty(row => row.ArticleReason, reason)
            .SetProperty(row => row.ArticleText, (string?)null)
            .SetProperty(row => row.ArticleTitle, (string?)null)
            .SetProperty(row => row.ArticleAuthor, (string?)null)
            .SetProperty(row => row.ArticlePublishedAtUtc, (DateTimeOffset?)null)
            .SetProperty(row => row.ArticleRetryAtUtc, (DateTimeOffset?)null), ct);
    }

    private IDataProtector Protector(Guid owner, Guid subscription, NewsCredentialUse use, string origin) =>
        protection.CreateProtector("TaylorOS.NewsCredential.v1", owner.ToString("N"), subscription.ToString("N"), use.ToString(), origin);

    private static IQueryable<NewsCredential> Find(TayOsDbContext db, Guid subscription, NewsCredentialUse use) =>
        db.NewsCredentials.Where(row => row.SubscriptionId == subscription && row.Use == use);

    private Task<bool> ChangeAsync(Guid owner, Func<TayOsDbContext, Task<bool>> change, CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(owner, ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
            if (!await change(db))
            {
                return false;
            }
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        });
}
