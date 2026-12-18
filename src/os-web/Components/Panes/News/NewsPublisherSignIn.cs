using System.Collections.Concurrent;
using System.Text.Json;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

/// <summary>
/// Runs publisher sign-in through the separate browser worker. Pending attempts are bound to the owner here, so one
/// owner can never finish another owner's window, and they expire after <see cref="AttemptLifetime"/>.
/// </summary>
internal sealed class NewsPublisherSignIn(
    NewsPublisherCatalog catalog,
    INewsBrowserWorker browser,
    INewsPublisherSessionSettings sessions,
    NewsFetchCancellation fetches,
    TimeProvider time) : INewsPublisherSignIn
{
    internal static readonly TimeSpan AttemptLifetime = TimeSpan.FromMinutes(10);
    internal const string Expired = "The sign-in window closed or expired. Start signing in again.";

    private readonly ConcurrentDictionary<(Guid Owner, string Publisher), Attempt> _attempts = new();

    public async Task<List<NewsPublisherView>> ListAsync(Guid owner, CancellationToken ct)
    {
        if (catalog.All.Count == 0)
        {
            return [];
        }
        var saved = (await sessions.ListAsync(owner, ct)).ToDictionary(session => session.PublisherId, StringComparer.Ordinal);
        return catalog.All.Select(publisher =>
        {
            var session = saved.GetValueOrDefault(publisher.Id);
            return new NewsPublisherView(publisher.Id, publisher.Name, publisher.Origin, publisher.AuthorizedApiUrl,
                session?.Status, session?.AllowRemoteArticleText == true, Pending(owner, publisher.Id) is not null,
                publisher.UsesBrowserSignIn && browser.IsAvailable);
        }).ToList();
    }

    public async Task StartAsync(Guid owner, string publisherId, CancellationToken ct)
    {
        var publisher = BrowserPublisher(publisherId);
        if (_attempts.TryRemove((owner, publisher.Id), out var previous))
        {
            await CancelQuietlyAsync(previous.Id, ct);
        }
        var host = new Uri(publisher.Origin).IdnHost;
        var id = await CallWorkerAsync(() => browser.StartAsync(
            new NewsBrowserSignInRequest(publisher.SignInUrl!, [.. publisher.NavigationOrigins], host), ct));
        _attempts[(owner, publisher.Id)] = new Attempt(id, time.GetUtcNow() + AttemptLifetime);
    }

    public async Task FinishAsync(Guid owner, string publisherId, CancellationToken ct)
    {
        var publisher = BrowserPublisher(publisherId);
        if (!_attempts.TryRemove((owner, publisher.Id), out var attempt) || attempt.ExpiresAt <= time.GetUtcNow())
        {
            if (attempt is not null)
            {
                await CancelQuietlyAsync(attempt.Id, ct);
            }
            throw new FeedInputException(Expired);
        }
        var cookies = await CallWorkerAsync(() => browser.FinishAsync(attempt.Id, ct)) ?? throw new FeedInputException(Expired);
        var host = new Uri(publisher.Origin).IdnHost;
        var now = time.GetUtcNow();
        var session = cookies.Where(cookie => cookie.IsValidFor(host) && !cookie.IsExpired(now))
            .Take(NewsPublisherCookie.MaxCookies).ToArray();
        if (session.Length == 0)
        {
            throw new FeedInputException($"No signed-in session for {publisher.Name} was found. Complete every sign-in step "
                + "in the window before choosing Finish sign-in, then start again.");
        }
        if (!await sessions.SaveAsync(owner, publisher.Id, publisher.Origin, session, ct))
        {
            throw new FeedInputException("The publisher session was not saved. Start signing in again.");
        }
        fetches.CancelOwner(owner);
    }

    public async Task CancelAsync(Guid owner, string publisherId, CancellationToken ct)
    {
        if (_attempts.TryRemove((owner, publisherId), out var attempt))
        {
            await CancelQuietlyAsync(attempt.Id, ct);
        }
    }

    public async Task<bool> SignOutAsync(Guid owner, string publisherId, CancellationToken ct)
    {
        await CancelAsync(owner, publisherId, ct);
        var signedOut = await sessions.SignOutAsync(owner, publisherId, ct);
        if (signedOut)
        {
            fetches.CancelOwner(owner);
        }
        return signedOut;
    }

    public Task<bool> SetConsentAsync(Guid owner, string publisherId, bool allow, CancellationToken ct) =>
        sessions.SetConsentAsync(owner, publisherId, allow, ct);

    private Attempt? Pending(Guid owner, string publisherId) =>
        _attempts.TryGetValue((owner, publisherId), out var attempt) && attempt.ExpiresAt > time.GetUtcNow() ? attempt : null;

    private NewsPublisher BrowserPublisher(string publisherId) =>
        catalog.Find(publisherId) is { UsesBrowserSignIn: true } publisher
            ? browser.IsAvailable ? publisher : throw new FeedInputException(NewsBrowserClient.Unavailable)
            : throw new FeedInputException("This publisher isn't on the supported sign-in list; its articles stay excerpt-only.");

    private async Task CancelQuietlyAsync(string attemptId, CancellationToken ct)
    {
        try
        {
            await browser.CancelAsync(attemptId, ct);
        }
        catch (FeedInputException)
        {
            // The worker closes abandoned windows itself when their attempt expires.
        }
    }

    private static async Task<T> CallWorkerAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (JsonException)
        {
            throw new FeedInputException(NewsBrowserClient.Unavailable);
        }
    }

    private sealed record Attempt(string Id, DateTimeOffset ExpiresAt);
}
