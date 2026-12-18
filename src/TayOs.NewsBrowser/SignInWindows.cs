using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using TayOs.Services.News;

namespace TayOs.NewsBrowser;

internal sealed class NewsBrowserWorkerOptions
{
    /// <summary>The shared key the dashboard sends. The worker rejects every request until it is set.</summary>
    public string? Key { get; set; }
    /// <summary>Show the window. Only tests turn this off.</summary>
    public bool Headless { get; set; }
    /// <summary>An installed browser channel such as <c>chrome</c> or <c>msedge</c>; empty uses Playwright's Chromium.</summary>
    public string? Channel { get; set; }
    public int MaxWindows { get; set; } = 4;
    public TimeSpan WindowLifetime { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>Routed requests in progress across all windows, each buffering up to 16 MiB until the browser has it.</summary>
    public int MaxConcurrentRequests { get; set; } = BrowserUpstream.DefaultMaxConcurrentRequests;
}

internal interface IBrowserWindow : IAsyncDisposable
{
    /// <summary>Raised when the owner closes the window or the browser exits.</summary>
    event Action? Closed;
    Task<IReadOnlyList<NewsPublisherCookie>> CookiesAsync(CancellationToken ct);
}

internal interface IBrowserHost
{
    Task<IBrowserWindow> OpenAsync(NewsBrowserSignInRequest request, CancellationToken ct);
}

/// <summary>
/// Open sign-in windows by attempt id. Each window is a fresh browser context with no saved profile, closed when the
/// attempt finishes, is cancelled, is closed by the owner or expires. Nothing is written to disk.
/// </summary>
internal sealed class SignInWindows(IBrowserHost host, IOptions<NewsBrowserWorkerOptions> options, TimeProvider time,
    ILogger<SignInWindows> logger) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private int _reserved;

    internal int Count => _windows.Count;

    internal async Task<string?> StartAsync(NewsBrowserSignInRequest request, CancellationToken ct)
    {
        // Reserve a slot before opening, so concurrent starts can't all see space. The window holds it until disposed.
        if (Interlocked.Increment(ref _reserved) > options.Value.MaxWindows)
        {
            Interlocked.Decrement(ref _reserved);
            return null;
        }
        IBrowserWindow browserWindow;
        try
        {
            browserWindow = await host.OpenAsync(request, ct);
        }
        catch
        {
            Interlocked.Decrement(ref _reserved);
            throw;
        }
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var window = new Window(browserWindow, request.CookieHost, () => Interlocked.Decrement(ref _reserved));
        _windows[id] = window;
        window.Expiry = time.CreateTimer(_ => _ = CloseAsync(id, "expired"), null, options.Value.WindowLifetime, Timeout.InfiniteTimeSpan);
        browserWindow.Closed += () => _ = CloseAsync(id, "closed");
        logger.LogInformation("Opened a sign-in window for {Host}.", request.CookieHost);
        return id;
    }

    /// <summary>Returns the cookies for the publisher host and closes the window, or null if the attempt is gone.</summary>
    internal async Task<NewsPublisherCookie[]?> FinishAsync(string id, CancellationToken ct)
    {
        if (!_windows.TryRemove(id, out var window))
        {
            return null;
        }
        try
        {
            var cookies = await window.Browser.CookiesAsync(ct);
            return cookies.Where(cookie => cookie.IsValidFor(window.CookieHost)).Take(NewsPublisherCookie.MaxCookies).ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation("The sign-in window for {Host} closed before it finished.", window.CookieHost);
            return null;
        }
        finally
        {
            await window.DisposeAsync();
        }
    }

    internal async Task<bool> CloseAsync(string id, string reason = "cancelled")
    {
        if (!_windows.TryRemove(id, out var window))
        {
            return false;
        }
        logger.LogInformation("Sign-in window for {Host} {Reason}.", window.CookieHost, reason);
        await window.DisposeAsync();
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _windows.Keys)
        {
            await CloseAsync(id, "shut down");
        }
    }

    private sealed class Window(IBrowserWindow browser, string cookieHost, Action release) : IAsyncDisposable
    {
        private int _disposed;

        internal IBrowserWindow Browser => browser;
        internal string CookieHost => cookieHost;
        internal ITimer? Expiry { get; set; }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            Expiry?.Dispose();
            try
            {
                await browser.DisposeAsync();
            }
            catch (Exception)
            {
                // The window may already be gone.
            }
            finally
            {
                release();
            }
        }
    }
}
