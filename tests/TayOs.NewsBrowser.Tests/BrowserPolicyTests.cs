using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services.News;
using Xunit;

namespace TayOs.NewsBrowser.Tests;

[Trait("Category", "Unit")]
public sealed class BrowserRequestPolicyTests
{
    private const string Publisher = "https://publisher.example.test";
    private const string Identity = "https://id.example.test";

    [Theory]
    [InlineData("http://publisher.example.test/sign-in", "NotHttps")]
    [InlineData("ftp://publisher.example.test/file", "NotHttps")]
    [InlineData("file:///C:/Windows/win.ini", "NotHttps")]
    [InlineData("https://127.0.0.1/admin", "NotPublic")]
    [InlineData("https://10.1.2.3/", "NotPublic")]
    [InlineData("https://169.254.169.254/latest/meta-data", "NotPublic")]
    [InlineData("https://[::1]/", "NotPublic")]
    [InlineData("https://elsewhere.example.test/", "NavigationNotAllowed")]
    [InlineData("https://publisher.example.test:8443/", "NavigationNotAllowed")]
    [InlineData("https://publisher.example.test/sign-in", "Allowed")]
    [InlineData("https://id.example.test/authorize?state=x", "Allowed")]
    public void TopLevelNavigationStaysOnTheSignInOrigins(string url, string decision)
    {
        var expected = Enum.Parse<BrowserRequestDecision>(decision);
        var policy = new BrowserRequestPolicy([Publisher, Identity]);

        Assert.Equal(expected, policy.Check(url, "GET", topLevelNavigation: true, 0, out var target));
        Assert.Equal(expected == BrowserRequestDecision.Allowed, target is not null);
    }

    [Theory]
    [InlineData("https://cdn.example.test/app.js", "GET", 0, "Allowed")]
    [InlineData("https://192.168.1.1/router", "GET", 0, "NotPublic")]
    [InlineData("http://cdn.example.test/app.js", "GET", 0, "NotHttps")]
    [InlineData("https://cdn.example.test/upload", "CONNECT", 0, "MethodNotAllowed")]
    [InlineData("https://cdn.example.test/upload", "TRACE", 0, "MethodNotAllowed")]
    [InlineData("https://cdn.example.test/upload", "POST", BrowserRequestPolicy.MaxRequestBodyBytes + 1, "BodyTooLarge")]
    public void SubrequestsMayLeaveTheOriginButNotThePublicHttpsPolicy(string url, string method, int body, string decision)
    {
        var expected = Enum.Parse<BrowserRequestDecision>(decision);
        var policy = new BrowserRequestPolicy([Publisher]);

        Assert.Equal(expected, policy.Check(url, method, topLevelNavigation: false, body, out _));
    }

    [Fact]
    public void AWindowHasARequestBudget()
    {
        var policy = new BrowserRequestPolicy([Publisher]);
        for (var i = 0; i < BrowserRequestPolicy.MaxRequests; i++)
        {
            Assert.Equal(BrowserRequestDecision.Allowed, policy.Check(Publisher + "/a", "GET", false, 0, out _));
        }

        Assert.Equal(BrowserRequestDecision.TooManyRequests, policy.Check(Publisher + "/a", "GET", false, 0, out _));
    }

    [Theory]
    [InlineData(Publisher + "/sign-in", new[] { Publisher }, "publisher.example.test", true)]
    [InlineData(Identity + "/authorize", new[] { Publisher, Identity }, "publisher.example.test", true)]
    [InlineData("https://elsewhere.example.test/sign-in", new[] { Publisher }, "publisher.example.test", false)]
    [InlineData(Publisher + "/sign-in", new[] { Publisher }, "id.example.test", false)]
    [InlineData("http://publisher.example.test/sign-in", new[] { "http://publisher.example.test" }, "publisher.example.test", false)]
    [InlineData(Publisher + "/sign-in", new[] { Publisher + "/path" }, "publisher.example.test", false)]
    [InlineData("https://10.0.0.1/sign-in", new[] { "https://10.0.0.1" }, "10.0.0.1", false)]
    [InlineData(Publisher + "/sign-in", new string[0], "publisher.example.test", false)]
    public void StartRequestsAreValidated(string signIn, string[] origins, string cookieHost, bool valid)
    {
        Assert.Equal(valid, BrowserRequestPolicy.IsValid(new NewsBrowserSignInRequest(signIn, origins, cookieHost)));
    }
}

[Trait("Category", "Unit")]
public sealed class BrowserUpstreamTests
{
    private static readonly Uri Target = new("https://publisher.example.test/sign-in");

    [Fact]
    public async Task AttachmentResponsesAreBlockedAsDownloads()
    {
        using var upstream = Upstream(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
            response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "payload.exe" };
            return response;
        });

        var error = await Assert.ThrowsAsync<BrowserRequestBlockedException>(() =>
            upstream.SendAsync(Target, "GET", [], null, default));

        Assert.Equal("Downloads are disabled.", error.Message);
    }

    [Fact]
    public async Task OversizedResponsesAreBlockedEvenWithoutALength()
    {
        using var upstream = Upstream(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnknownLengthStream(BrowserUpstream.MaxResponseBytes + 1))
        });

        await Assert.ThrowsAsync<BrowserRequestBlockedException>(() => upstream.SendAsync(Target, "GET", [], null, default));
    }

    [Fact]
    public async Task HopByHopHeadersAreDroppedAndCookiesAreKeptSeparate()
    {
        HttpRequestMessage? sent = null;
        using var upstream = Upstream(request =>
        {
            sent = request;
            var response = new HttpResponseMessage(HttpStatusCode.Found) { Content = new StringContent("ok") };
            response.Headers.Location = new Uri("/home", UriKind.Relative);
            response.Headers.Add("Set-Cookie", ["session=synthetic-one; Secure; HttpOnly", "pref=synthetic-two; Secure"]);
            response.Headers.Add("Alt-Svc", "h3=\":443\"");
            return response;
        });

        var result = await upstream.SendAsync(Target, "POST",
        [
            new("Host", "internal.example.test"), new("Proxy-Authorization", "Basic synthetic"), new(":authority", "x"),
            new("Cookie", "csrf=synthetic"), new("Content-Type", "application/x-www-form-urlencoded")
        ], "user=fixture"u8.ToArray(), default);

        Assert.NotNull(sent);
        Assert.False(sent.Headers.Contains("Proxy-Authorization"));
        Assert.Null(sent.Headers.Host);
        Assert.Equal("csrf=synthetic", Assert.Single(sent.Headers.GetValues("Cookie")));
        Assert.Equal("application/x-www-form-urlencoded", sent.Content?.Headers.ContentType?.MediaType);
        Assert.Equal(302, result.Status);
        Assert.Contains(result.Headers, header => header.Key == "Set-Cookie"
            && header.Value == "session=synthetic-one; Secure; HttpOnly\npref=synthetic-two; Secure");
        Assert.DoesNotContain(result.Headers, header => header.Key == "Alt-Svc");
    }

    [Fact]
    public async Task SlowResponsesTimeOutOnTheInjectedClock()
    {
        var time = new FakeTimeProvider();
        var started = new TaskCompletionSource();
        using var upstream = new BrowserUpstream(new HttpMessageInvoker(new Handler(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        })), time);

        var send = upstream.SendAsync(Target, "GET", [], null, default);
        await started.Task;
        time.Advance(BrowserUpstream.Timeout);

        Assert.Equal("The request timed out.", (await Assert.ThrowsAsync<BrowserRequestBlockedException>(() => send)).Message);
    }

    [Theory]
    [InlineData("https://localhost/")]
    [InlineData("https://localhost.:8443/")]
    public async Task NamesThatResolveToLoopbackAreBlockedWhenConnecting(string url)
    {
        using var upstream = new BrowserUpstream(new HttpMessageInvoker(BrowserUpstream.CreateHandler()), TimeProvider.System);

        await Assert.ThrowsAsync<BrowserRequestBlockedException>(() => upstream.SendAsync(new Uri(url), "GET", [], null, default));
    }

    [Fact]
    public void NavigationRedirectsBecomeRoutedRefreshesThatKeepCookies()
    {
        var response = new UpstreamResponse(302,
            [new("Location", "/next?a=1&b=\"x\""), new("Set-Cookie", "session=synthetic"), new("X-Other", "dropped")], []);

        Assert.True(BrowserUpstream.IsRedirect(response, Target, out var location));
        var page = BrowserUpstream.AsNavigationRedirect(response, location!);

        Assert.Equal(200, page.Status);
        Assert.Contains(page.Headers, header => header is { Key: "Set-Cookie", Value: "session=synthetic" });
        Assert.DoesNotContain(page.Headers, header => header.Key == "X-Other");
        Assert.Contains("url=https://publisher.example.test/next?a=1&amp;b=%22x%22\"", System.Text.Encoding.UTF8.GetString(page.Body));
        Assert.Throws<BrowserRequestBlockedException>(() =>
            BrowserUpstream.AsNavigationRedirect(response, new Uri("javascript:alert(1)")));
        Assert.Throws<BrowserRequestBlockedException>(() =>
            BrowserUpstream.AsNavigationRedirect(response, new Uri("http://publisher.example.test/")));
    }

    [Fact]
    public async Task SubresourceRedirectsAreCheckedEachHopAndCredentialsStayOnTheOrigin()
    {
        var sent = new List<(string Url, string Method, string? Cookie)>();
        using var upstream = Upstream(request =>
        {
            sent.Add((request.RequestUri!.AbsoluteUri, request.Method.Method,
                request.Headers.TryGetValues("Cookie", out var cookie) ? cookie.Single() : null));
            var response = new HttpResponseMessage(request.RequestUri.AbsolutePath switch
            {
                "/start" => HttpStatusCode.SeeOther,
                "/away" => HttpStatusCode.Found,
                _ => HttpStatusCode.OK
            }) { Content = new StringContent("ok") };
            response.Headers.Location = request.RequestUri.AbsolutePath switch
            {
                "/start" => new Uri("https://cdn.example.test/away"),
                "/away" => new Uri("https://publisher.example.test/end"),
                _ => null
            };
            response.Headers.Add("Set-Cookie", $"from{request.RequestUri.Host.Split('.')[0]}=synthetic");
            return response;
        });
        var checkedHops = new List<string>();

        var result = await upstream.SendFollowingAsync(new Uri("https://publisher.example.test/start"), "POST",
            [new("Cookie", "session=synthetic"), new("Content-Type", "text/plain")], "x"u8.ToArray(),
            (next, _) => { checkedHops.Add(next.AbsoluteUri); return next; }, default);

        Assert.Equal(
        [
            ("https://publisher.example.test/start", "POST", "session=synthetic"),
            ("https://cdn.example.test/away", "GET", null),
            ("https://publisher.example.test/end", "GET", "session=synthetic; frompublisher=synthetic")
        ], sent);
        Assert.Equal(["https://cdn.example.test/away", "https://publisher.example.test/end"], checkedHops);
        Assert.Equal("frompublisher=synthetic\nfrompublisher=synthetic",
            Assert.Single(result.Headers, header => header.Key == "Set-Cookie").Value);
        await Assert.ThrowsAsync<BrowserRequestBlockedException>(() => upstream.SendFollowingAsync(
            new Uri("https://publisher.example.test/start"), "GET", [], null, (_, _) => null, default));
    }

    [Fact]
    public async Task SubresourceRedirectsApplyEachHopsCookiesByDomainPathAndExpiry()
    {
        var sent = new List<(string Path, string Method, string? Body, string? Cookie)>();
        using var upstream = Upstream(request =>
        {
            sent.Add((request.RequestUri!.AbsolutePath, request.Method.Method, request.Content?.ReadAsStringAsync().Result,
                request.Headers.TryGetValues("Cookie", out var cookie) ? cookie.Single() : null));
            var response = new HttpResponseMessage(request.RequestUri.AbsolutePath == "/api/start"
                ? HttpStatusCode.TemporaryRedirect : HttpStatusCode.OK) { Content = new StringContent("ok") };
            if (request.RequestUri.AbsolutePath == "/api/start")
            {
                response.Headers.Location = new Uri("/api/challenge/step", UriKind.Relative);
                response.Headers.Add("Set-Cookie",
                [
                    "challenge=synthetic-challenge; Path=/api/challenge", "stale=; Max-Age=0", "wide=synthetic-wide; Domain=example.test",
                    "foreign=synthetic-foreign; Domain=other.test", "elsewhere=synthetic-elsewhere; Path=/account"
                ]);
            }
            return response;
        });

        await upstream.SendFollowingAsync(new Uri("https://publisher.example.test/api/start"), "POST",
            [new("Cookie", "session=synthetic; stale=synthetic-old"), new("Content-Type", "application/json")], "{}"u8.ToArray(),
            (next, _) => next, default);

        // 307 keeps the method and body. The next hop gets the cookies that apply to it, most specific path first,
        // without the deleted, foreign-domain or other-path ones.
        Assert.Equal(("/api/challenge/step", "POST", "{}"), (sent[1].Path, sent[1].Method, sent[1].Body));
        Assert.Equal("challenge=synthetic-challenge; wide=synthetic-wide; session=synthetic", sent[1].Cookie);
    }

    [Fact]
    public void MethodPreservingNavigationRedirectsSubmitTheSameFormToTheNewAddress()
    {
        var response = new UpstreamResponse(307, [new("Location", "/verify"), new("Set-Cookie", "step=synthetic")], []);
        var location = new Uri("https://publisher.example.test/verify");

        var form = Html(BrowserUpstream.AsNavigationRedirect(response, location, "POST", "application/x-www-form-urlencoded",
            "user=fixture&token=a%26%22b&user=second"u8.ToArray()));

        Assert.Contains("<form method=\"post\" action=\"https://publisher.example.test/verify\" enctype=\"application/x-www-form-urlencoded\"", form);
        Assert.Contains("<input type=\"hidden\" name=\"user\" value=\"fixture\"><input type=\"hidden\" name=\"token\" value=\"a&amp;&quot;b\">" +
            "<input type=\"hidden\" name=\"user\" value=\"second\">", form);
        Assert.Contains("HTMLFormElement.prototype.submit.call(document.forms[0])", form);
        Assert.DoesNotContain("http-equiv", form);

        var multipart = Html(BrowserUpstream.AsNavigationRedirect(response with { Status = 308 }, location, "POST",
            "multipart/form-data; boundary=fixture",
            "--fixture\r\nContent-Disposition: form-data; name=\"code\"\r\n\r\n123456\r\n--fixture--\r\n"u8.ToArray()));
        Assert.Contains("enctype=\"multipart/form-data\"", multipart);
        Assert.Contains("<input type=\"hidden\" name=\"code\" value=\"123456\">", multipart);

        // A 302 or 303 after a form is a GET, so it stays a refresh.
        Assert.Contains("http-equiv=\"refresh\"", Html(BrowserUpstream.AsNavigationRedirect(response with { Status = 303 }, location,
            "POST", "application/x-www-form-urlencoded", "user=fixture"u8.ToArray())));
        Assert.Throws<BrowserRequestBlockedException>(() => BrowserUpstream.AsNavigationRedirect(response, location, "POST",
            "multipart/form-data; boundary=fixture",
            "--fixture\r\nContent-Disposition: form-data; name=\"file\"; filename=\"id.png\"\r\n\r\nx\r\n--fixture--\r\n"u8.ToArray()));
        Assert.Throws<BrowserRequestBlockedException>(() =>
            BrowserUpstream.AsNavigationRedirect(response, location, "POST", "application/json", "{}"u8.ToArray()));

        static string Html(UpstreamResponse page) => System.Text.Encoding.UTF8.GetString(page.Body);
    }

    [Fact]
    public async Task RoutedRequestsShareAWorkerWideLimitUntilTheBrowserHasTheResponse()
    {
        var time = new FakeTimeProvider();
        var sends = 0;
        using var upstream = new BrowserUpstream(new HttpMessageInvoker(new Handler((_, _) =>
        {
            Interlocked.Increment(ref sends);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") });
        })), time, maxConcurrentRequests: 2);
        var fulfilled = new TaskCompletionSource();
        var waiting = 0;

        var requests = Enumerable.Range(0, 3).Select(_ => upstream.ForwardAsync(Target, "GET", [], null, navigation: false,
            (next, _) => next, async _ => { Interlocked.Increment(ref waiting); await fulfilled.Task; }, default)).ToArray();
        while (Volatile.Read(ref waiting) < 2)
        {
            await Task.Yield();
        }

        // Two responses are buffered while the browser takes them, so the third request isn't even sent.
        Assert.Equal(2, sends);
        time.Advance(BrowserUpstream.Timeout);
        Assert.Equal("Too many sign-in requests are in progress.",
            (await Assert.ThrowsAsync<BrowserRequestBlockedException>(() => requests[2])).Message);
        fulfilled.SetResult();
        await Task.WhenAll(requests[..2]);
        await upstream.ForwardAsync(Target, "GET", [], null, navigation: false, (next, _) => next, _ => Task.CompletedTask, default);
        Assert.Equal(3, sends);
    }
    [Fact]
    public void TheHandlerUsesNoProxyCookiesOrRedirects()
    {
        using var handler = BrowserUpstream.CreateHandler();

        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        Assert.False(handler.AllowAutoRedirect);
        Assert.NotNull(handler.ConnectCallback);
    }

    private static BrowserUpstream Upstream(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new HttpMessageInvoker(new Handler((request, _) => Task.FromResult(respond(request)))), new FakeTimeProvider());

    internal sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class UnknownLengthStream(long length) : Stream
    {
        private long _remaining = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, _remaining);
            _remaining -= read;
            return read;
        }
    }
}
