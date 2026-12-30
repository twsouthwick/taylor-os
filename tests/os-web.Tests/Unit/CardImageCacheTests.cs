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
using TayOs.Tests.Infrastructure;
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
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"]));
        using var proxyCache = Cache(transport, clock, new CardImagePolicy(["images.test"], new Uri("https://proxy.test/img")));

        var direct = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);
        Assert.Equal(direct, await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default));
        var proxied = await proxyCache.LoadAsync(Owner, new Uri("https://images.test/b.png"), default);
        Assert.Null(await proxyCache.LoadAsync(Owner, new Uri("https://other.test/b.png"), default));
        Assert.Null(await new CardImageCache(new HttpClient(transport), CardImagePolicy.BlockAll, clock,
            NullLogger<CardImageCache>.Instance).LoadAsync(Owner, new Uri("https://images.test/a.png"), default));

        Assert.Equal(["https://images.test/a.png", "https://proxy.test/img?url=https%3A%2F%2Fimages.test%2Fb.png"],
            transport.Requests.Select(uri => uri.AbsoluteUri));
        Assert.StartsWith(ICardImageStore.RoutePrefix + "/", direct);
        Assert.StartsWith(ICardImageStore.RoutePrefix + "/", proxied);
        Assert.DoesNotContain("images.test", direct);
        Assert.Null(cache.Read(Key(direct), Guid.NewGuid()));
        var image = Assert.IsType<CardImageCache.CachedImage>(cache.Read(Key(direct), Owner));
        Assert.Equal(Png, image.Bytes);
        Assert.Equal("image/png", image.ContentType);

        var other = await cache.LoadAsync(Guid.NewGuid(), new Uri("https://images.test/a.png"), default);
        Assert.NotEqual(direct, other);
        Assert.Equal(3, transport.Requests.Count);

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Null(cache.Read(Key(direct), Owner));
        Assert.NotEqual(direct, await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default));
        Assert.Equal(4, transport.Requests.Count);
    }

    public static TheoryData<string> Rejected => ["redirect", "status", "html", "svg", "too-large", "no-store", "no-cache", "max-age=0"];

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
            "no-store" => Image(Png, "image/png", noStore: true),
            "no-cache" => Image(Png, "image/png", noCache: true),
            _ => Image(Png, "image/png", maxAge: TimeSpan.Zero),
        });
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"]));
        var source = new Uri("https://images.test/a.png");

        Assert.Null(await cache.LoadAsync(Owner, source, default));
        Assert.Null(await cache.LoadAsync(Owner, source, default));
        Assert.Single(transport.Requests);

        clock.Advance(CardImageCache.FailureLifetime + TimeSpan.FromSeconds(1));
        Assert.Null(await cache.LoadAsync(Owner, source, default));
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task ShortMaxAgeIsAnUpperBoundOnReuse()
    {
        var clock = new FakeTimeProvider();
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromSeconds(10)));
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"]));
        var url = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);

        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Null(cache.Read(Key(url), Owner));
    }

    [Fact]
    public async Task AFullDownloadQueueRefusesAnotherImage()
    {
        // Arrange
        var release = new TaskCompletionSource();
        var transport = new Transport(async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Image(Png, "image/png");
        });
        using var cache = Cache(transport, new FakeTimeProvider(), new CardImagePolicy(["images.test"]));
        var pending = Enumerable.Range(0, CardImageCache.MaxPendingDownloads)
            .Select(i => cache.LoadAsync(Owner, new Uri($"https://images.test/{i}.png"), default).AsTask()).ToArray();

        // Act
        var extra = await cache.LoadAsync(Owner, new Uri("https://images.test/extra.png"), default);

        // Assert
        Assert.Null(extra);
        release.SetResult();
        Assert.All(await Task.WhenAll(pending), Assert.NotNull);
    }

    [Fact]
    public async Task ACallersCancellationStopsItsWaitButNotTheSharedDownload()
    {
        // Arrange
        var release = new TaskCompletionSource();
        var transport = new Transport(async (_, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Image(Png, "image/png");
        });
        using var cache = Cache(transport, new FakeTimeProvider(), new CardImagePolicy(["images.test"]));
        var source = new Uri("https://images.test/a.png");
        using var gone = new CancellationTokenSource();
        var abandoned = cache.LoadAsync(Owner, source, gone.Token).AsTask();

        // Act
        gone.Cancel();
        var joined = cache.LoadAsync(Owner, source, default).AsTask();
        release.SetResult();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.NotNull(await joined);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task QueuedDownloadsTimeOutWithTheRunningOnesAndFreeTheQueue()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var next = new Uri("https://images.test/next.png");
        var transport = new Transport(async (request, ct) =>
        {
            if (request.RequestUri == next)
                return Image(Png, "image/png");
            if (Interlocked.Increment(ref started) == 4)
                running.SetResult();
            await new TaskCompletionSource().Task.WaitAsync(ct);
            return Image(Png, "image/png");
        });
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"]));
        var pending = Enumerable.Range(0, CardImageCache.MaxPendingDownloads)
            .Select(i => cache.LoadAsync(Owner, new Uri($"https://images.test/{i}.png"), default).AsTask()).ToArray();
        await running.Task;

        // Act
        // The deadline includes queue time, so downloads still queued behind the four running ones time out with them.
        clock.Advance(CardImageCache.Timeout);
        var timedOut = await Task.WhenAll(pending);
        var loaded = await cache.LoadAsync(Owner, next, default);

        // Assert
        Assert.All(timedOut, Assert.Null);
        Assert.InRange(transport.Requests.Count(uri => uri != next), 4, CardImageCache.MaxPendingDownloads - 1);
        Assert.NotNull(loaded);
    }

    [Fact]
    public async Task TheTransportRefusesNonPublicDestinations()
    {
        using var client = new HttpClient(CardImageCache.CreateHandler(trustedProxy: null));
        using var cache = new CardImageCache(client, new CardImagePolicy(["127.0.0.1"]), TimeProvider.System,
            NullLogger<CardImageCache>.Instance);

        Assert.Null(await cache.LoadAsync(Owner, new Uri("https://127.0.0.1/a.png"), default));
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://127.0.0.1/a.png"));
        Assert.IsType<DestinationBlockedException>(ex.InnerException);
    }

    [Fact]
    public async Task OnlyAnOwnerReadsCachedImagesAndUnknownKeysAreNotFound()
    {
        using var cache = Cache(new Transport(_ => Image(Png, "image/png")), TimeProvider.System, new CardImagePolicy(["images.test"]));
        var url = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);
        await using var app = await StartAsync(cache);

        using var anonymous = app.GetTestClient();
        using var anonymousResponse = await anonymous.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        using var nonOwner = await SignInAsync(app, owner: false);
        using var nonOwnerResponse = await nonOwner.GetAsync(url);
        Assert.Equal(HttpStatusCode.Forbidden, nonOwnerResponse.StatusCode);

        using var otherOwner = await SignInAsync(app, owner: true);
        using var otherOwnerResponse = await otherOwner.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, otherOwnerResponse.StatusCode);
        Assert.Empty(await otherOwnerResponse.Content.ReadAsByteArrayAsync());

        using var client = await SignInAsync(app, owner: true, Owner);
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

    private static readonly Guid Owner = Guid.NewGuid();

    private static Guid Key(string? url) => Guid.Parse(url![(ICardImageStore.RoutePrefix.Length + 1)..]);

    private static CardImageCache Cache(Transport transport, TimeProvider clock, CardImagePolicy policy) =>
        new(new HttpClient(transport), policy, clock, NullLogger<CardImageCache>.Instance);

    private static HttpResponseMessage Image(byte[] bytes, string type, TimeSpan? maxAge = null, bool noStore = false,
        bool noCache = false)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        response.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = maxAge, NoStore = noStore, NoCache = noCache };
        return response;
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public Transport(Func<HttpRequestMessage, HttpResponseMessage> respond)
            : this((request, _) => Task.FromResult(respond(request)))
        {
        }

        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests)
                Requests.Add(request.RequestUri!);
            return respond(request, ct);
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
        app.UseAuthentication();
        app.Use((HttpContext context, RequestDelegate next) =>
        {
            if (OwnerIdentity.GetOwnerId(context.User) is { } owner)
                context.Features.Set(TestUsers.Features(owner));
            return next(context);
        });
        app.UseAuthorization();
        app.MapCardImages();
        app.MapGet("/test/sign-in/{owner:bool}", (bool owner, Guid? id, HttpContext context) => context.SignInAsync(
            new ClaimsPrincipal(new ClaimsIdentity(owner ? [new Claim(OwnerIdentity.ClaimType, (id ?? Guid.NewGuid()).ToString())] : [], scheme))));
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpClient> SignInAsync(WebApplication app, bool owner, Guid? id = null)
    {
        var client = app.GetTestClient();
        using var response = await client.GetAsync($"/test/sign-in/{owner}{(id is { } value ? $"?id={value}" : "")}");
        response.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("Cookie", Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return client;
    }
}
