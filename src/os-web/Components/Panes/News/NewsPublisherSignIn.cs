using System.Collections.Concurrent;
using System.Text.Json;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

/// <summary>
/// Runs publisher sign-in through the separate browser worker. Pending attempts are bound to the current user, so one
/// owner can never finish another owner's window, and they expire after <see cref="AttemptLifetime"/>. Also manages
/// the publishers the owner adds to their supported list, which pass the same validation as configured ones.
/// </summary>
internal sealed class NewsPublisherSignIn(
    NewsPublisherCatalog catalog,
    INewsBrowserWorker browser,
    INewsPublisherSessionSettings sessions,
    NewsFetchCancellation fetches,
    TimeProvider time,
    NewsPublisherSignInAttempts attempts,
    ICurrentUser currentUser,
    INewsPublisherEntries? entries = null) : INewsPublisherSignIn
{
    internal static readonly TimeSpan AttemptLifetime = TimeSpan.FromMinutes(10);
    internal const string Expired = "The sign-in window closed or expired. Start signing in again.";

    private readonly ConcurrentDictionary<(Guid Owner, string Publisher), NewsPublisherSignInAttempts.Attempt> _attempts = attempts.Pending;

    private Guid Owner => currentUser.User.Id;

    public bool CanAddPublishers => entries is not null;

    public async Task<List<NewsPublisherView>> ListAsync(CancellationToken ct)
    {
        var publishers = await catalog.ForCurrentUserAsync(ct);
        if (publishers.All.Count == 0)
        {
            return [];
        }
        var saved = (await sessions.ListAsync(ct)).ToDictionary(session => session.PublisherId, StringComparer.Ordinal);
        return publishers.All.Select(publisher =>
        {
            // A session saved for another origin, such as before the publisher was edited, isn't this publisher's.
            var session = saved.GetValueOrDefault(publisher.Id) is { } match && match.Origin == publisher.Origin ? match : null;
            return new NewsPublisherView(publisher.Id, publisher.Name, publisher.Origin, publisher.AuthorizedApiUrl,
                session?.Status, session?.AllowRemoteArticleText == true, Pending(publisher.Id) is not null,
                publisher.UsesBrowserSignIn && browser.IsAvailable)
            {
                IsCustom = publisher.IsCustom,
                SignInUrl = publisher.SignInUrl,
                NavigationOrigins = [.. publisher.NavigationOrigins.Where(origin => origin != publisher.Origin)]
            };
        }).ToList();
    }

    public async Task AddAsync(NewsPublisherInput input, CancellationToken ct)
    {
        var store = Entries();
        var entry = Validate(NewsPublisherCatalog.NewId(), input);
        EnsureNotConfigured(entry);
        EnsureSaved(await store.AddAsync(entry, ct), entry);
    }

    public async Task UpdateAsync(string publisherId, NewsPublisherInput input, CancellationToken ct)
    {
        var store = Entries();
        if (catalog.Configured.Find(publisherId) is not null)
        {
            throw new FeedInputException("Configured publishers can't be changed here. Update News:Publishers instead.");
        }
        var entry = Validate(publisherId, input);
        EnsureNotConfigured(entry);
        await CancelAsync(publisherId, ct);
        EnsureSaved(await store.UpdateAsync(entry, ct), entry);
        fetches.CancelOwner(Owner);
    }

    public async Task<bool> RemoveAsync(string publisherId, CancellationToken ct)
    {
        var store = Entries();
        if (catalog.Configured.Find(publisherId) is not null)
        {
            throw new FeedInputException("Configured publishers can't be removed here. Update News:Publishers instead.");
        }
        await CancelAsync(publisherId, ct);
        var removed = await store.RemoveAsync(publisherId, ct);
        if (removed)
        {
            fetches.CancelOwner(Owner);
        }
        return removed;
    }

    public async Task StartAsync(string publisherId, CancellationToken ct)
    {
        var publisher = await BrowserPublisherAsync(publisherId, ct);
        if (_attempts.TryRemove((Owner, publisher.Id), out var previous))
        {
            await CancelQuietlyAsync(previous.Id, ct);
        }
        var host = new Uri(publisher.Origin).IdnHost;
        var id = await CallWorkerAsync(() => browser.StartAsync(
            new NewsBrowserSignInRequest(publisher.SignInUrl!, [.. publisher.NavigationOrigins], host), ct));
        _attempts[(Owner, publisher.Id)] = new NewsPublisherSignInAttempts.Attempt(id, time.GetUtcNow() + AttemptLifetime);
    }

    public async Task FinishAsync(string publisherId, CancellationToken ct)
    {
        var publisher = await BrowserPublisherAsync(publisherId, ct);
        if (!_attempts.TryRemove((Owner, publisher.Id), out var attempt) || attempt.ExpiresAt <= time.GetUtcNow())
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
        if (!await sessions.SaveAsync(publisher.Id, publisher.Origin, session, ct, publisher.IsCustom))
        {
            throw new FeedInputException("The publisher session was not saved. Start signing in again.");
        }
        fetches.CancelOwner(Owner);
    }

    public async Task CancelAsync(string publisherId, CancellationToken ct)
    {
        if (_attempts.TryRemove((Owner, publisherId), out var attempt))
        {
            await CancelQuietlyAsync(attempt.Id, ct);
        }
    }

    public async Task<bool> SignOutAsync(string publisherId, CancellationToken ct)
    {
        await CancelAsync(publisherId, ct);
        var signedOut = await sessions.SignOutAsync(publisherId, ct);
        if (signedOut)
        {
            fetches.CancelOwner(Owner);
        }
        return signedOut;
    }

    public Task<bool> SetConsentAsync(string publisherId, bool allow, CancellationToken ct) =>
        sessions.SetConsentAsync(publisherId, allow, ct);

    private NewsPublisherSignInAttempts.Attempt? Pending(string publisherId) =>
        _attempts.TryGetValue((Owner, publisherId), out var attempt) && attempt.ExpiresAt > time.GetUtcNow() ? attempt : null;

    private async Task<NewsPublisher> BrowserPublisherAsync(string publisherId, CancellationToken ct) =>
        (await catalog.ForCurrentUserAsync(ct)).Find(publisherId) is { UsesBrowserSignIn: true } publisher
            ? browser.IsAvailable ? publisher : throw new FeedInputException(NewsBrowserClient.Unavailable)
            : throw new FeedInputException("This publisher isn't on the supported sign-in list; its articles stay excerpt-only.");

    private INewsPublisherEntries Entries() =>
        entries ?? throw new FeedInputException("Adding publishers isn't available in this host.");

    private static NewsPublisherEntry Validate(string id, NewsPublisherInput input)
    {
        try
        {
            return NewsPublisherCatalog.ValidateEntry(id, input);
        }
        catch (FormatException ex)
        {
            throw new FeedInputException(ex.Message);
        }
    }

    private void EnsureNotConfigured(NewsPublisherEntry entry)
    {
        if (catalog.Configured.ContainsOrigin(entry.Origin))
        {
            throw new FeedInputException($"{entry.Origin} is already a configured publisher.");
        }
    }

    private static void EnsureSaved(NewsPublisherChange change, NewsPublisherEntry entry) => _ = change switch
    {
        NewsPublisherChange.Saved => true,
        NewsPublisherChange.Missing => throw new FeedInputException("This publisher was already removed."),
        NewsPublisherChange.DuplicateOrigin => throw new FeedInputException($"You already added a publisher for {entry.Origin}."),
        NewsPublisherChange.Limit => throw new FeedInputException(
            $"You can add up to {NewsPublisherStore.MaxPublishers} publishers. Remove one to add another."),
        _ => throw new ArgumentOutOfRangeException(nameof(change))
    };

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
}

/// <summary>Pending publisher sign-in attempts for every owner, kept across circuits until they finish or expire.</summary>
internal sealed class NewsPublisherSignInAttempts
{
    internal ConcurrentDictionary<(Guid Owner, string Publisher), Attempt> Pending { get; } = new();

    internal sealed record Attempt(string Id, DateTimeOffset ExpiresAt);
}
