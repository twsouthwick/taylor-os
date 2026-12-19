using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;

namespace TayOs.Services.News;

internal sealed record NewsPublisherSessionView(string PublisherId, string Origin, NewsCredentialStatus Status,
    bool AllowRemoteArticleText);

internal sealed record NewsPublisherFetchSession(Guid Revision, IReadOnlyList<NewsPublisherCookie> Cookies);

internal interface INewsPublisherSessions
{
    Task<NewsPublisherFetchSession?> ReadForFetchAsync(Guid owner, string publisherId, string origin, CancellationToken ct);
    Task<bool> IsCurrentAsync(Guid owner, string publisherId, Guid revision, CancellationToken ct);
    /// <summary>Expires the owner's sessions whose saved cookies have all expired, whether or not any article needs them.</summary>
    Task<int> ExpireDueAsync(Guid owner, CancellationToken ct);
}

internal interface INewsPublisherSessionSettings
{
    Task<List<NewsPublisherSessionView>> ListAsync(Guid owner, CancellationToken ct);
    /// <param name="ownerAdded">True for a publisher the owner added; the session is saved only while it's still listed at this origin.</param>
    Task<bool> SaveAsync(Guid owner, string publisherId, string origin, IReadOnlyList<NewsPublisherCookie> cookies, CancellationToken ct,
        bool ownerAdded = false);
    Task<bool> SignOutAsync(Guid owner, string publisherId, CancellationToken ct);
    Task<bool> SetConsentAsync(Guid owner, string publisherId, bool allow, CancellationToken ct);
}

internal sealed class NewsPublisherSessionStore(OwnerScopedDbContextFactory contexts, IDataProtectionProvider protection,
    TimeProvider time) : INewsPublisherSessions, INewsPublisherSessionSettings
{
    internal const string SignInReason = "Publisher sign-in required. Sign in to the publisher again to read full articles.";
    internal const string SignedOutReason = "Signed out of the publisher. Sign in again to read full articles.";

    public Task<List<NewsPublisherSessionView>> ListAsync(Guid owner, CancellationToken ct) =>
        PersistenceAccessException.TranslateAsync(async () =>
        {
            await using var db = await contexts.CreateDbContextAsync(owner, ct);
            var now = time.GetUtcNow();
            var rows = await db.NewsPublisherSessions.AsNoTracking().OrderBy(row => row.PublisherId)
                .Select(row => new { row.PublisherId, row.Origin, row.Status, row.AllowRemoteArticleText, row.ExpiresAtUtc })
                .ToListAsync(ct);
            // A session whose cookies have all expired is reported as needing sign-in before the next refresh expires it.
            return rows.Select(row => row.Status == NewsCredentialStatus.Connected && row.ExpiresAtUtc <= now
                ? new NewsPublisherSessionView(row.PublisherId, row.Origin, NewsCredentialStatus.SignInRequired, false)
                : new NewsPublisherSessionView(row.PublisherId, row.Origin, row.Status, row.AllowRemoteArticleText)).ToList();
        });

    public Task<bool> SaveAsync(Guid owner, string publisherId, string origin, IReadOnlyList<NewsPublisherCookie> cookies,
        CancellationToken ct, bool ownerAdded = false) => ChangeAsync(owner, async db =>
    {
        if (PublicDestinationPolicy.HttpsOrigin(origin) != origin || cookies.Count is 0 or > NewsPublisherCookie.MaxCookies
            || cookies.Any(cookie => !cookie.IsValidFor(new Uri(origin).IdnHost))
            || (ownerAdded && !await NewsPublisherStore.ExistsAsync(db, publisherId, origin, ct)))
        {
            return false;
        }
        var session = await db.NewsPublisherSessions.SingleOrDefaultAsync(row => row.PublisherId == publisherId, ct);
        if (session is null)
        {
            session = new NewsPublisherSession { OwnerId = owner, PublisherId = publisherId, Origin = origin };
            db.NewsPublisherSessions.Add(session);
        }
        session.Origin = origin;
        session.ProtectedState = Protector(owner, publisherId, origin).Protect(JsonSerializer.SerializeToUtf8Bytes(cookies));
        session.Status = NewsCredentialStatus.Connected;
        session.Revision = Guid.NewGuid();
        session.ExpiresAtUtc = cookies.All(cookie => cookie.ExpiresAtUtc is not null) ? cookies.Max(cookie => cookie.ExpiresAtUtc) : null;
        session.AllowRemoteArticleText = false;
        // Recheck this publisher's articles on the next refresh, including ones that previously needed sign-in or were
        // read without the session and kept only their excerpt.
        await db.NewsEntries.Where(row => row.ArticlePublisherId == publisherId
            || ((row.ArticleStatus == ArticleAvailability.SignInRequired || row.ArticleStatus == ArticleAvailability.FeedExcerptOnly)
                && row.Url!.StartsWith(origin + "/"))).ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.ArticleStatus, (ArticleAvailability?)null)
            .SetProperty(row => row.ArticleReason, (string?)null)
            .SetProperty(row => row.ArticleText, (string?)null)
            .SetProperty(row => row.ArticleTitle, (string?)null)
            .SetProperty(row => row.ArticleAuthor, (string?)null)
            .SetProperty(row => row.ArticlePublishedAtUtc, (DateTimeOffset?)null)
            .SetProperty(row => row.ArticleRetryAtUtc, (DateTimeOffset?)null), ct);
        return true;
    }, ct);

    public Task<bool> SignOutAsync(Guid owner, string publisherId, CancellationToken ct) => ChangeAsync(owner, async db =>
    {
        var session = await db.NewsPublisherSessions.SingleOrDefaultAsync(row => row.PublisherId == publisherId, ct);
        if (session is null || session.Status == NewsCredentialStatus.Revoked)
        {
            return false;
        }
        session.ProtectedState = null;
        session.Status = NewsCredentialStatus.Revoked;
        session.Revision = Guid.NewGuid();
        session.AllowRemoteArticleText = false;
        await RequireSignInAsync(db, publisherId, SignedOutReason, ct);
        return true;
    }, ct);

    public Task<bool> SetConsentAsync(Guid owner, string publisherId, bool allow, CancellationToken ct) =>
        ChangeAsync(owner, async db =>
        {
            var session = await db.NewsPublisherSessions.SingleOrDefaultAsync(
                row => row.PublisherId == publisherId && row.Status == NewsCredentialStatus.Connected, ct);
            if (session is null)
            {
                return false;
            }
            session.AllowRemoteArticleText = allow;
            return true;
        }, ct);

    public async Task<NewsPublisherFetchSession?> ReadForFetchAsync(Guid owner, string publisherId, string origin, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        var row = await db.NewsPublisherSessions.AsNoTracking()
            .Where(row => row.PublisherId == publisherId && row.Origin == origin
                && row.Status == NewsCredentialStatus.Connected && row.ProtectedState != null)
            .Select(row => new { row.Revision, row.ProtectedState }).SingleOrDefaultAsync(ct);
        if (row is null)
        {
            return null;
        }
        NewsPublisherCookie[]? cookies;
        try
        {
            cookies = JsonSerializer.Deserialize<NewsPublisherCookie[]>(Protector(owner, publisherId, origin).Unprotect(row.ProtectedState!));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            cookies = null; // An unreadable session is treated as signed out.
        }
        var now = time.GetUtcNow();
        var live = cookies?.Where(cookie => !cookie.IsExpired(now)).ToArray() ?? [];
        return new NewsPublisherFetchSession(row.Revision, live);
    }

    public async Task<bool> IsCurrentAsync(Guid owner, string publisherId, Guid revision, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        var now = time.GetUtcNow();
        return await db.NewsPublisherSessions.AnyAsync(row => row.PublisherId == publisherId && row.Revision == revision
            && row.Status == NewsCredentialStatus.Connected && row.ProtectedState != null
            && (row.ExpiresAtUtc == null || row.ExpiresAtUtc > now), ct);
    }

    /// <summary>
    /// Marks the session that was used for a fetch as expired, unless the owner has since signed in again. Call it in the
    /// caller's transaction, under the owner lock.
    /// </summary>
    internal static async Task<bool> ExpireAsync(TayOsDbContext db, string publisherId, Guid revision, string reason,
        CancellationToken ct)
    {
        var expired = await db.NewsPublisherSessions
            .Where(row => row.PublisherId == publisherId && row.Revision == revision && row.Status == NewsCredentialStatus.Connected)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, NewsCredentialStatus.SignInRequired)
                .SetProperty(row => row.ProtectedState, (byte[]?)null)
                .SetProperty(row => row.AllowRemoteArticleText, false), ct);
        if (expired == 0)
        {
            return false;
        }
        await RequireSignInAsync(db, publisherId, reason, ct);
        return true;
    }

    public async Task<int> ExpireDueAsync(Guid owner, CancellationToken ct)
    {
        var count = 0;
        await ChangeAsync(owner, async db =>
        {
            count = 0;
            var now = time.GetUtcNow();
            var due = await db.NewsPublisherSessions
                .Where(row => row.Status == NewsCredentialStatus.Connected && row.ExpiresAtUtc <= now)
                .Select(row => new { row.PublisherId, row.Revision }).ToListAsync(ct);
            foreach (var session in due)
            {
                count += await ExpireAsync(db, session.PublisherId, session.Revision, SignInReason, ct) ? 1 : 0;
            }
            return count > 0;
        }, ct);
        return count;
    }

    private static Task<int> RequireSignInAsync(TayOsDbContext db, string publisherId, string reason, CancellationToken ct) =>
        db.NewsEntries.Where(row => row.ArticlePublisherId == publisherId).ExecuteUpdateAsync(setters => setters
            .SetProperty(row => row.ArticleStatus, ArticleAvailability.SignInRequired)
            .SetProperty(row => row.ArticleReason, reason)
            .SetProperty(row => row.ArticleText, (string?)null)
            .SetProperty(row => row.ArticleTitle, (string?)null)
            .SetProperty(row => row.ArticleAuthor, (string?)null)
            .SetProperty(row => row.ArticlePublishedAtUtc, (DateTimeOffset?)null)
            .SetProperty(row => row.ArticleRetryAtUtc, (DateTimeOffset?)null), ct);

    private IDataProtector Protector(Guid owner, string publisherId, string origin) =>
        protection.CreateProtector("TaylorOS.NewsPublisherSession.v1", owner.ToString("N"), publisherId, origin);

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
