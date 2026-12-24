using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Cards;
using TayOs.Components.Panes;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class CardImageEndpointTests
{
    private static readonly Uri Source = new("https://images.example.test/chart.png?signature=synthetic");
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgYGAAAAAEAAH2FzhVAAAAAElFTkSuQmCC");

    [Fact]
    public async Task OnlyTheOwnerCanFetchAndReadTheImage()
    {
        var upstream = new ImageUpstream((request, _) =>
        {
            Assert.Equal(Source, request.RequestUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.Null(request.Headers.Referrer);
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(PngResponse());
        });
        await using var app = await StartAsync(upstream);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var key = Register(app, owner);
        var otherKey = Register(app, other);
        Assert.NotEqual(key, otherKey);
        Assert.Equal(0, upstream.Calls);

        using var anonymous = app.GetTestClient();
        using var anonymousResponse = await anonymous.GetAsync(Path(key));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        Assert.Null(anonymousResponse.Headers.Location);

        using var nonOwner = await SignInAsync(app, null);
        using var forbidden = await nonOwner.GetAsync(Path(key));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Null(forbidden.Headers.Location);

        using var otherOwner = await SignInAsync(app, other);
        await AssertMissingAsync(otherOwner, key);
        Assert.Equal(0, upstream.Calls);

        using var client = await SignInAsync(app, owner);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "browser-only");
        client.DefaultRequestHeaders.Referrer = new Uri("https://dashboard.example.test/owner-page");
        using var hit = await client.GetAsync(Path(key));
        Assert.Equal(HttpStatusCode.OK, hit.StatusCode);
        Assert.Equal("image/png", hit.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await hit.Content.ReadAsByteArrayAsync());
        Assert.True(hit.Headers.CacheControl?.Private);
        Assert.True(hit.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", Assert.Single(hit.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("same-origin", Assert.Single(hit.Headers.GetValues("Cross-Origin-Resource-Policy")));
        Assert.Null(hit.Headers.Location);

        await AssertMissingAsync(otherOwner, key);
        await AssertMissingAsync(client, Guid.NewGuid());
        using var byUrl = await client.GetAsync($"{ICardImageLinks.RoutePrefix}?url={Uri.EscapeDataString(Source.AbsoluteUri)}");
        Assert.Equal(HttpStatusCode.NotFound, byUrl.StatusCode);
        Assert.Equal(1, upstream.Calls);

        Assert.Equal(Png, await otherOwner.GetByteArrayAsync(Path(otherKey)));
        Assert.Equal(2, upstream.Calls);
    }

    [Fact]
    public async Task ReusesBytesAndExpiresTheKeyAtTheUpstreamFreshnessBoundary()
    {
        var clock = new FakeTimeProvider();
        var upstream = new ImageUpstream((_, _) =>
        {
            var response = PngResponse();
            response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromSeconds(3) };
            response.Headers.Age = TimeSpan.FromSeconds(1);
            return Task.FromResult(response);
        });
        await using var app = await StartAsync(upstream, clock);
        var owner = Guid.NewGuid();
        var key = Register(app, owner);
        using var client = await SignInAsync(app, owner);

        Assert.Equal(Png, await client.GetByteArrayAsync(Path(key)));
        clock.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal(key, Register(app, owner));
        Assert.Equal(Png, await client.GetByteArrayAsync(Path(key)));
        Assert.Equal(1, upstream.Calls);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await AssertMissingAsync(client, key);
        Assert.Equal(1, upstream.Calls);
        var freshKey = Register(app, owner);
        Assert.NotEqual(key, freshKey);
        Assert.Equal(Png, await client.GetByteArrayAsync(Path(freshKey)));
        Assert.Equal(2, upstream.Calls);
    }

    [Theory]
    [InlineData("image/jpeg", "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACP/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AP7//2Q==")]
    [InlineData("image/gif", "R0lGODdhAQABAIAAAAAAAAAAACwAAAAAAQABAAAIBAABBAQAOw==")]
    [InlineData("image/webp", "UklGRhoAAABXRUJQVlA4TA4AAAAvAAAAAAcQEf0PRET/Aw==")]
    public async Task ServesTheValidatedRasterType(string contentType, string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        var upstream = new ImageUpstream((_, _) =>
        {
            var response = PngResponse(new ByteArrayContent(bytes));
            response.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            return Task.FromResult(response);
        });
        await using var app = await StartAsync(upstream);
        var owner = Guid.NewGuid();
        var key = Register(app, owner);
        using var client = await SignInAsync(app, owner);

        using var response = await client.GetAsync(Path(key));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
    }

    [Theory]
    [InlineData("wrong-mime")]
    [InlineData("not-an-image")]
    [InlineData("oversized-header")]
    [InlineData("oversized-stream")]
    [InlineData("redirect")]
    [InlineData("no-store")]
    [InlineData("private")]
    [InlineData("no-cache")]
    [InlineData("max-age=0")]
    [InlineData("vary")]
    [InlineData("expires")]
    public async Task RejectsIneligibleUpstreamResponsesWithoutABrowserFallback(string kind)
    {
        var upstream = new ImageUpstream((_, _) => Task.FromResult(ResponseFor(kind)));
        await using var app = await StartAsync(upstream);
        var owner = Guid.NewGuid();
        var key = Register(app, owner);
        using var client = await SignInAsync(app, owner);

        await AssertMissingAsync(client, key);
        await AssertMissingAsync(client, key);
        Assert.Equal(1, upstream.Calls);
    }

    [Fact]
    public async Task DeadlineAlsoCancelsAStalledResponseBody()
    {
        var clock = new FakeTimeProvider();
        var stream = new StalledStream();
        var upstream = new ImageUpstream((_, _) => Task.FromResult(PngResponse(new StreamContent(stream))));
        await using var app = await StartAsync(upstream, clock);
        var owner = Guid.NewGuid();
        var key = Register(app, owner);
        using var client = await SignInAsync(app, owner);

        var response = AssertMissingAsync(client, key);
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(8));
        await response;
    }

    private static HttpResponseMessage ResponseFor(string kind)
    {
        var response = kind switch
        {
            "not-an-image" => PngResponse(new ByteArrayContent("<svg></svg>"u8.ToArray())),
            "oversized-stream" => PngResponse(new StreamContent(new UnseekableStream(new byte[CardImageFetcher.MaxBytes + 1]))),
            _ => PngResponse()
        };
        switch (kind)
        {
            case "wrong-mime":
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("image/svg+xml");
                break;
            case "oversized-header":
                response.Content.Headers.ContentLength = CardImageFetcher.MaxBytes + 1;
                break;
            case "redirect":
                response.StatusCode = HttpStatusCode.Redirect;
                response.Headers.Location = new Uri("https://unapproved.example.test/final.png");
                break;
            case "vary":
                response.Headers.Vary.Add("*");
                break;
            case "expires":
                response.Content.Headers.Expires = DateTimeOffset.UnixEpoch;
                break;
            case "no-cache" or "no-store" or "private" or "max-age=0":
                response.Headers.CacheControl = CacheControlHeaderValue.Parse(kind);
                break;
        }
        return response;
    }

    private static HttpResponseMessage PngResponse(HttpContent? content = null)
    {
        content ??= new ByteArrayContent(Png);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static async Task<WebApplication> StartAsync(ImageUpstream upstream, TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["Cards:Images:AllowedHosts:0"] = Source.Host;
        builder.AddSignIn();
        builder.Services.PostConfigure<CookieAuthenticationOptions>(OidcSignIn.CookieScheme, options =>
        {
            options.SessionStore = null;
            options.Events.OnValidatePrincipal = _ => Task.CompletedTask;
        });
        builder.Services.AddScoped<CurrentUserScope>();
        builder.Services.AddScoped<ICurrentUser>(services => services.GetRequiredService<CurrentUserScope>());
        builder.Services.AddSingleton(clock ?? new FakeTimeProvider());
        builder.Services.AddCardImages();
        builder.Services.AddHttpClient(CardImageFetcher.ClientName).ConfigurePrimaryHttpMessageHandler(() => upstream);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseHttpCurrentUser();
        app.UseAuthorization();
        app.MapCardImages();
        app.MapPost("/test/sign-in", (Guid? owner, HttpContext context) => context.SignInAsync(
            new ClaimsPrincipal(new ClaimsIdentity(owner is { } id ? [new Claim(OwnerIdentity.ClaimType, id.ToString())] : [],
                OidcSignIn.CookieScheme))));
        await app.StartAsync();
        return app;
    }

    private static Guid Register(WebApplication app, Guid owner)
    {
        using var scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUserScope>().BindDatabaseOwner(owner);
        return Assert.IsType<Guid>(scope.ServiceProvider.GetRequiredService<ICardImageLinks>().Register(Source));
    }

    private static async Task<HttpClient> SignInAsync(WebApplication app, Guid? owner)
    {
        var client = app.GetTestClient();
        using var response = await client.PostAsync(owner is { } id ? $"/test/sign-in?owner={id:D}" : "/test/sign-in", null);
        response.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("Cookie", Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return client;
    }

    private static async Task AssertMissingAsync(HttpClient client, Guid key)
    {
        using var response = await client.GetAsync(Path(key));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        Assert.Null(response.Headers.Location);
    }

    private static string Path(Guid key) => $"{ICardImageLinks.RoutePrefix}/{key:D}";

    private sealed class ImageUpstream(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        private int _calls;
        internal int Calls => Volatile.Read(ref _calls);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return send(request, cancellationToken);
        }
    }

    private class UnseekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class StalledStream() : UnseekableStream([])
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
