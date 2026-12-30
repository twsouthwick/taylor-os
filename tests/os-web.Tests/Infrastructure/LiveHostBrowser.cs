using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace TayOs.Tests.Infrastructure;

internal static class LiveHostBrowser
{
    // The first circuit in a cold test host can take longer to connect than Playwright's default wait.
    public static Task WaitForDashboardNavigationReadyAsync(this IPage page) =>
        Expect(page.Locator(".dashboard-shell.navigation-ready")).ToBeVisibleAsync(new() { Timeout = 30_000 });

    /// <summary>
    /// Serves a live test host's page subresources (scripts, styles, initializers) through Playwright rather than
    /// Chromium's network stack. Chromium aborts in-flight requests with <c>net::ERR_NETWORK_CHANGED</c> whenever the
    /// host's network interfaces or addresses change, for example while containers start or stop. A dropped
    /// <c>blazor.web.js</c> leaves the prerendered page without a circuit, so the test would wait forever for
    /// interactivity. Navigations, the Blazor circuit and <c>/health</c> still use the browser's own network so their
    /// address space, WebSocket transport and any page routes a test adds behave as they do for a real browser.
    /// </summary>
    public static Task ServeSubresourcesAsync(this IBrowserContext context, Uri origin) =>
        context.RouteAsync(new Uri(origin, "/**").AbsoluteUri, async route =>
        {
            var path = new Uri(route.Request.Url).AbsolutePath;
            if (route.Request.IsNavigationRequest || path.StartsWith("/_blazor", StringComparison.Ordinal) || path == "/health")
            {
                await route.FallbackAsync();
                return;
            }

            await route.FulfillAsync(new() { Response = await route.FetchAsync(new() { MaxRedirects = 0 }) });
        });
}
