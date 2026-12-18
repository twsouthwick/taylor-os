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
    Task<bool> ExpireAsync(Guid owner, string publisherId, Guid revision, CancellationToken ct);
}

internal interface INewsPublisherSessionSettings
{
    Task<List<NewsPublisherSessionView>> ListAsync(Guid owner, CancellationToken ct);
    Task<bool> SaveAsync(Guid owner, string publisherId, string origin, IReadOnlyList<NewsPublisherCookie> cookies, CancellationToken ct);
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
            return await db.NewsPublisherSessions.AsNoTracking().OrderBy(row => row.PublisherId)
                .Select(row => new NewsPublisherSessionView(row.PublisherId, row.Origin, row.Status, row.AllowRemoteArticleText))
                .ToListAsync(ct);
        });

    public Task<bool> SaveAsync(Guid owner, string publisherId, string origin, IReadOnlyList<NewsPublisherCookie> cookies,
        CancellationToken ct) => ChangeAsync(owner, async db =>
    {
        if (PublicDestinationPolicy.HttpsOrigin(origin) != origin || cookies.Count is 0 or > NewsPublisherCookie.MaxCookies
            || cookies.Any(cookie => !cookie.IsValidFor(new Uri(origin).IdnHost)))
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
        // Recheck this publisher's articles on the next refresh, including ones that previously needed sign-in.
        await db.NewsEntries.Where(row => row.ArticlePublisherId == publisherId
            || (row.ArticleStatus == ArticleAvailability.SignInRequired && row.Url!.StartsWith(origin + "/"))).ExecuteUpdateAsync(setters => setters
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
        return await db.NewsPublisherSessions.AnyAsync(row => row.PublisherId == publisherId && row.Revision == revision
            && row.Status == NewsCredentialStatus.Connected && row.ProtectedState != null, ct);
    }

    /// <summary>Marks the session that was used for a fetch as expired, unless the owner has since signed in again.</summary>
    public Task<bool> ExpireAsync(Guid owner, string publisherId, Guid revision, CancellationToken ct) =>
        ChangeAsync(owner, async db =>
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
            await RequireSignInAsync(db, publisherId, SignInReason, ct);
            return true;
        }, ct);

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
