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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TayOs.Cards;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class CardImageCacheTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];

    [Fact]
    public async Task FetchesApprovedImagesOnceAndServesThemUnderOpaqueKeys()
    {
        var clock = new FakeTimeProvider();
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromMinutes(10)));
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"], new Uri("https://proxy.test/img")));

        var direct = await cache.LoadAsync(new Uri("https://images.test/a.png"), default);
        Assert.Equal(direct, await cache.LoadAsync(new Uri("https://images.test/a.png"), default));
        var proxied = await cache.LoadAsync(new Uri("https://other.test/b.png"), default);
        Assert.Null(await new CardImageCache(new HttpClient(transport), CardImagePolicy.BlockAll, clock,
            NullLogger<CardImageCache>.Instance).LoadAsync(new Uri("https://images.test/a.png"), default));

        Assert.Equal(["https://images.test/a.png", "https://proxy.test/img?url=https%3A%2F%2Fother.test%2Fb.png"],
            transport.Requests.Select(uri => uri.AbsoluteUri));
        Assert.StartsWith(ICardImageStore.RoutePrefix + "/", direct);
        Assert.StartsWith(ICardImageStore.RoutePrefix + "/", proxied);
        Assert.DoesNotContain("images.test", direct);
        var image = Assert.IsType<CardImageCache.CachedImage>(cache.Read(Key(direct)));
        Assert.Equal(Png, image.Bytes);
        Assert.Equal("image/png", image.ContentType);

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Null(cache.Read(Key(direct)));
        Assert.NotEqual(direct, await cache.LoadAsync(new Uri("https://images.test/a.png"), default));
        Assert.Equal(3, transport.Requests.Count);
    }

    public static TheoryData<string> Rejected => ["redirect", "status", "html", "svg", "too-large", "no-store"];

    [Theory]
    [MemberData(nameof(Rejected))]
    public async Task IneligibleResponsesAreNotCachedOrRetriedImmediately(string kind)
    {
        var clock = new FakeTimeProvider();
        var transport = new Transport(_ => kind switch
        {
            "redirect" => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://evil.test/") } },
            "status" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "html" => Image("<html></html>"u8.ToArray(), "text/html"),
            "svg" => Image("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray(), "image/svg+xml"),
            "too-large" => Image(new byte[CardImageCache.MaxImageBytes + 1], "image/png"),
            _ => Image(Png, "image/png", noStore: true),
        });
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"]));
        var source = new Uri("https://images.test/a.png");

        Assert.Null(await cache.LoadAsync(source, default));
        Assert.Null(await cache.LoadAsync(source, default));
        Assert.Single(transport.Requests);

        clock.Advance(CardImageCache.FailureLifetime + TimeSpan.FromSeconds(1));
        Assert.Null(await cache.LoadAsync(source, default));
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task TheTransportRefusesNonPublicDestinations()
    {
        using var client = new HttpClient(CardImageCache.CreateHandler(trustedProxy: null));
        using var cache = new CardImageCache(client, new CardImagePolicy(["127.0.0.1"]), TimeProvider.System,
            NullLogger<CardImageCache>.Instance);

        Assert.Null(await cache.LoadAsync(new Uri("https://127.0.0.1/a.png"), default));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://127.0.0.1/a.png"));
        Assert.IsType<DestinationBlockedException>(ex.InnerException);
    }

    [Fact]
    public async Task OnlyAnOwnerReadsCachedImagesAndUnknownKeysAreNotFound()
    {
        using var cache = Cache(new Transport(_ => Image(Png, "image/png")), TimeProvider.System, new CardImagePolicy(["images.test"]));
        var url = await cache.LoadAsync(new Uri("https://images.test/a.png"), default);
        await using var app = await StartAsync(cache);

        using var anonymous = app.GetTestClient();
        using var anonymousResponse = await anonymous.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        using var nonOwner = await SignInAsync(app, owner: false);
        using var nonOwnerResponse = await nonOwner.GetAsync(url);
        Assert.Equal(HttpStatusCode.Forbidden, nonOwnerResponse.StatusCode);

        using var client = await SignInAsync(app, owner: true);
        using var hit = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, hit.StatusCode);
        Assert.Equal("image/png", hit.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await hit.Content.ReadAsByteArrayAsync());
        Assert.True(hit.Headers.CacheControl?.Private);
        Assert.Equal("nosniff", Assert.Single(hit.Headers.GetValues("X-Content-Type-Options")));

        using var missing = await client.GetAsync($"{ICardImageStore.RoutePrefix}/{Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.True(missing.Headers.CacheControl?.NoStore);
        using var malformed = await client.GetAsync($"{ICardImageStore.RoutePrefix}/https%3A%2F%2Fimages.test%2Fa.png");
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
    }

    private static Guid Key(string? url) => Guid.Parse(url![(ICardImageStore.RoutePrefix.Length + 1)..]);

    private static CardImageCache Cache(Transport transport, TimeProvider clock, CardImagePolicy policy) =>
        new(new HttpClient(transport), policy, clock, NullLogger<CardImageCache>.Instance);

    private static HttpResponseMessage Image(byte[] bytes, string type, TimeSpan? maxAge = null, bool noStore = false)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = maxAge, NoStore = noStore };
        return response;
    }

    private sealed class Transport(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private static async Task<WebApplication> StartAsync(CardImageCache images)
    {
        const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(images);
        builder.Services.AddAuthentication(scheme).AddCookie(options =>
        {
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
        builder.Services.AddAuthorizationBuilder().AddPolicy(OwnerIdentity.Policy,
            policy => policy.RequireAuthenticatedUser().RequireAssertion(context => OwnerIdentity.GetOwnerId(context.User) is not null));
        var app = builder.Build();
        app.MapCardImages();
        app.MapGet("/test/sign-in/{owner:bool}", (bool owner, HttpContext context) => context.SignInAsync(
            new ClaimsPrincipal(new ClaimsIdentity(owner ? [new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString())] : [], scheme))));
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpClient> SignInAsync(WebApplication app, bool owner)
    {
        var client = app.GetTestClient();
        using var response = await client.GetAsync($"/test/sign-in/{owner}");
        response.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("Cookie", Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return client;
    }
}
