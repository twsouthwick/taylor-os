using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TayOs.Services.News;
using Xunit;

namespace TayOs.NewsBrowser.Tests;

/// <summary>
/// Drives real headless Chromium against a synthetic publisher served by a fake upstream. No request reaches the network:
/// routed requests are answered by the fake, and anything that escapes routing hits the worker's unreachable proxy.
/// Needs Playwright's Chromium (<c>playwright.ps1 install chromium</c>).
/// </summary>
[Trait("Category", "Integration")]
public sealed class PlaywrightSignInTests
{
    private const string Origin = "https://publisher.example.test";

    [Fact]
    public async Task TheWindowKeepsThePublishersSessionAndBlocksEverythingOutsideThePolicy()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var publisher = new SyntheticPublisher();
        await using var host = new PlaywrightBrowserHost(
            new BrowserUpstream(new HttpMessageInvoker(new BrowserUpstreamTests.Handler(publisher.SendAsync)), TimeProvider.System),
            Options.Create(new NewsBrowserWorkerOptions { Headless = true }), new ListLogger());
        await using var windows = new SignInWindows(host, Options.Create(new NewsBrowserWorkerOptions()), TimeProvider.System,
            NullLogger<SignInWindows>.Instance);

        var id = await windows.StartAsync(new(Origin + "/sign-in", [Origin], "publisher.example.test"), timeout.Token);
        var report = await publisher.Report.Task.WaitAsync(timeout.Token);
        while (!ListLogger.Lines.Any(line => line.Contains(nameof(BrowserRequestDecision.NavigationNotAllowed))))
        {
            await Task.Delay(100, timeout.Token);
        }
        var cookies = await windows.FinishAsync(id!, timeout.Token);

        Assert.Equal("private=blocked&download=blocked&socket=closed&chain=ok", report);
        var cookie = Assert.Single(cookies!, cookie => cookie.Name == "session");
        Assert.Equal(("session", "synthetic-session-value", "/"), (cookie.Name, cookie.Value, cookie.Path));
        Assert.True(cookie.Secure && cookie.HttpOnly);
        // The sign-in form went through a 307, which kept its method and body and the cookie it set.
        Assert.Contains("POST publisher.example.test/login user=fixture", publisher.Seen);
        Assert.Contains("POST publisher.example.test/session user=fixture challenge", publisher.Seen);
        Assert.Contains("GET publisher.example.test/home", publisher.Seen);
        Assert.Contains("GET cdn.example.test/app.css", publisher.Seen);
        Assert.Contains("GET publisher.example.test/download", publisher.Seen);
        Assert.DoesNotContain(publisher.Seen, request => request.Contains("elsewhere.example.test") || request.Contains("127.0.0.1")
            || request.Contains("/ws"));
        Assert.Equal(0, windows.Count);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<PlaywrightBrowserHost>
    {
        public static ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception) + exception);
    }

    private sealed class SyntheticPublisher
    {
        public ConcurrentQueue<string> Seen { get; } = new();
        public TaskCompletionSource<string> Report { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            var body = request.Content is null ? "" : " " + await request.Content.ReadAsStringAsync(ct);
            var cookie = request.Headers.TryGetValues("Cookie", out var values) ? string.Join("; ", values) : "";
            var challenged = cookie.Contains("challenge=synthetic-challenge", StringComparison.Ordinal);
            Seen.Enqueue($"{request.Method} {url.Host}{url.AbsolutePath}{body}{(challenged && url.AbsolutePath == "/session" ? " challenge" : "")}");
            switch (url.AbsolutePath)
            {
                case "/sign-in":
                    return Html("""
                        <link rel="stylesheet" href="https://cdn.example.test/app.css">
                        <form method="post" action="/login"><input name="user" value="fixture"></form>
                        <script>document.forms[0].submit();</script>
                        """);
                case "/login":
                    var verify = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Content = new StringContent("") };
                    verify.Headers.Location = new Uri("/session", UriKind.Relative);
                    verify.Headers.Add("Set-Cookie", "challenge=synthetic-challenge; Path=/; Secure; HttpOnly; SameSite=Lax");
                    return verify;
                case "/session" when !challenged:
                    return new HttpResponseMessage(HttpStatusCode.Forbidden);
                case "/api/start":
                    var step = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect) { Content = new StringContent("") };
                    step.Headers.Location = new Uri("/api/step", UriKind.Relative);
                    step.Headers.Add("Set-Cookie", "step=synthetic-step; Path=/api; Secure");
                    return step;
                case "/api/step":
                    var ok = request.Method == HttpMethod.Post && body == " x" && cookie.Contains("step=synthetic-step", StringComparison.Ordinal);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ok ? "ok" : "bad") };
                case "/session":
                    var redirect = new HttpResponseMessage(HttpStatusCode.Found) { Content = new StringContent("") };
                    redirect.Headers.Location = new Uri("/home", UriKind.Relative);
                    redirect.Headers.Add("Set-Cookie", "session=synthetic-session-value; Path=/; Secure; HttpOnly; SameSite=Lax");
                    return redirect;
                case "/home":
                    return Html("""
                        <script>
                        const result = (promise) => promise.then(() => "reached", () => "blocked");
                        const socket = () => new Promise(resolve => {
                          try {
                            const ws = new WebSocket("wss://publisher.example.test/ws");
                            ws.onopen = () => resolve("open");
                            ws.onclose = () => resolve("closed");
                          } catch { resolve("closed"); }
                        });
                        (async () => {
                          const privateAddress = await result(fetch("https://127.0.0.1/private", { mode: "no-cors" }));
                          const download = await result(fetch("/download"));
                          const ws = await socket();
                          const chain = await fetch("/api/start", { method: "POST", body: "x" }).then(r => r.text(), () => "failed");
                          await fetch(`/report?private=${privateAddress}&download=${download}&socket=${ws}&chain=${chain}`);
                          location.href = "https://elsewhere.example.test/";
                        })();
                        </script>
                        """);
                case "/download":
                    var file = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("synthetic"u8.ToArray()) };
                    file.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "fixture.bin" };
                    return file;
                case "/report":
                    Report.TrySetResult(url.Query.TrimStart('?'));
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case "/app.css":
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("body{}", Encoding.UTF8, "text/css") };
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage Html(string html) =>
            new(HttpStatusCode.OK) { Content = new StringContent($"<!doctype html><html><body>{html}</body></html>", Encoding.UTF8, "text/html") };
    }
}
