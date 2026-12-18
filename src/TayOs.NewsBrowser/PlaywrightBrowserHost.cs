using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using TayOs.Services.News;

namespace TayOs.NewsBrowser;

/// <summary>
/// Opens sign-in windows in Chromium through Playwright. Each window is a new incognito-style context: no profile,
/// downloads and service workers disabled, WebSockets closed, and every request routed through
/// <see cref="BrowserRequestPolicy"/> and <see cref="BrowserUpstream"/>. The browser's own network stack points at an
/// unreachable proxy, so anything that escapes routing fails instead of reaching the network. The worker never fills
/// in forms, clicks or solves challenges; the owner completes every step.
/// </summary>
internal sealed class PlaywrightBrowserHost(BrowserUpstream upstream, IOptions<NewsBrowserWorkerOptions> options,
    ILogger<PlaywrightBrowserHost> logger) : IBrowserHost, IAsyncDisposable
{
    // Port 9 (discard) on loopback: a proxy that never answers.
    internal const string BlackholeProxy = "http://127.0.0.1:9";

    private readonly SemaphoreSlim _launch = new(1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    internal static BrowserTypeLaunchOptions LaunchOptions(NewsBrowserWorkerOptions options) => new()
    {
        Headless = options.Headless,
        Channel = string.IsNullOrWhiteSpace(options.Channel) ? null : options.Channel,
        ChromiumSandbox = true,
        Proxy = new Proxy { Server = BlackholeProxy, Bypass = "<-loopback>" },
        Args =
        [
            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
            "--disable-background-networking",
            "--dns-prefetch-disable",
            "--no-pings",
            "--disable-features=DnsOverHttps",
        ]
    };

    internal static BrowserNewContextOptions ContextOptions() => new()
    {
        AcceptDownloads = false,
        ServiceWorkers = ServiceWorkerPolicy.Block,
        IgnoreHTTPSErrors = false,
        BypassCSP = false,
        Permissions = [],
    };

    public async Task<IBrowserWindow> OpenAsync(NewsBrowserSignInRequest request, CancellationToken ct)
    {
        var browser = await BrowserAsync(ct);
        var context = await browser.NewContextAsync(ContextOptions());
        try
        {
            var policy = new BrowserRequestPolicy(request.NavigationOrigins);
            await context.RouteAsync("**/*", route => HandleAsync(route, policy));
            await context.RouteWebSocketAsync(new Regex(".*"), socket => _ = socket.CloseAsync());
            context.Download += (_, download) => _ = download.CancelAsync();
            var window = new PlaywrightWindow(context);
            var page = await context.NewPageAsync();
            await page.GotoAsync(request.SignInUrl, new PageGotoOptions { WaitUntil = WaitUntilState.Commit });
            return window;
        }
        catch
        {
            await context.CloseAsync();
            throw;
        }
    }

    private async Task HandleAsync(IRoute route, BrowserRequestPolicy policy)
    {
        var request = route.Request;
        try
        {
            var topLevel = request.IsNavigationRequest && request.Frame.ParentFrame is null;
            var body = request.PostDataBuffer;
            var decision = policy.Check(request.Url, request.Method, topLevel, body?.Length ?? 0, out var target);
            if (decision != BrowserRequestDecision.Allowed)
            {
                logger.LogInformation("Blocked a sign-in window request: {Decision}.", decision);
                await route.AbortAsync("blockedbyclient");
                return;
            }
            var headers = (await request.HeadersArrayAsync()).Select(header => new BrowserHeader(header.Name, header.Value)).ToList();
            UpstreamResponse response;
            if (request.IsNavigationRequest)
            {
                response = await upstream.SendAsync(target!, request.Method, headers, body, CancellationToken.None);
                if (BrowserUpstream.IsRedirect(response, target!, out var location))
                {
                    response = BrowserUpstream.AsNavigationRedirect(response, location!);
                }
            }
            else
            {
                response = await upstream.SendFollowingAsync(target!, request.Method, headers, body, (next, method) =>
                    policy.Check(next.AbsoluteUri, method, topLevelNavigation: false, 0, out var allowed) == BrowserRequestDecision.Allowed
                        ? allowed : null, CancellationToken.None);
            }
            await route.FulfillAsync(new RouteFulfillOptions { Status = response.Status, Headers = response.Headers, BodyBytes = response.Body });
        }
        catch (BrowserRequestBlockedException ex)
        {
            logger.LogInformation("Blocked a sign-in window response: {Reason}", ex.Message);
            await AbortQuietlyAsync(route);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException
            or PlaywrightException)
        {
            logger.LogInformation("A sign-in window request failed: {Error}.", ex.GetType().Name);
            await AbortQuietlyAsync(route);
        }
    }

    private static async Task AbortQuietlyAsync(IRoute route)
    {
        try
        {
            await route.AbortAsync("failed");
        }
        catch (PlaywrightException)
        {
            // The page or window already closed.
        }
    }

    private async Task<IBrowser> BrowserAsync(CancellationToken ct)
    {
        await _launch.WaitAsync(ct);
        try
        {
            if (_browser is { IsConnected: true })
            {
                return _browser;
            }
            _playwright ??= await Playwright.CreateAsync();
            _browser = await _playwright.Chromium.LaunchAsync(LaunchOptions(options.Value));
            return _browser;
        }
        finally
        {
            _launch.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.CloseAsync();
        }
        _playwright?.Dispose();
        _launch.Dispose();
    }

    private sealed class PlaywrightWindow : IBrowserWindow
    {
        private readonly IBrowserContext _context;

        internal PlaywrightWindow(IBrowserContext context)
        {
            _context = context;
            _context.Close += (_, _) => Closed?.Invoke();
            // Closing the last page is how the owner closes the window.
            _context.Page += (_, page) => Watch(page);
            foreach (var page in _context.Pages)
            {
                Watch(page);
            }
        }

        public event Action? Closed;

        private void Watch(IPage page) => page.Close += (_, _) =>
        {
            if (_context.Pages.Count == 0)
            {
                Closed?.Invoke();
            }
        };

        public async Task<IReadOnlyList<NewsPublisherCookie>> CookiesAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var cookies = await _context.CookiesAsync();
            return cookies.Select(cookie => new NewsPublisherCookie(cookie.Name, cookie.Value, cookie.Domain, cookie.Path,
                cookie.Expires > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(cookie.Expires * 1000)) : null,
                cookie.Secure, cookie.HttpOnly)).ToArray();
        }

        public async ValueTask DisposeAsync() => await _context.CloseAsync();
    }
}
