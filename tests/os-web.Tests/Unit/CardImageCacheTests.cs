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
        // Arrange
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromMinutes(10)));
        using var cache = Cache(transport, new FakeTimeProvider(), new CardImagePolicy(["images.test"]));
        var direct = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);

        // Act
        var repeated = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);

        // Assert
        Assert.Equal(direct, repeated);
        Assert.Equal(["https://images.test/a.png"], transport.Requests.Select(uri => uri.AbsoluteUri));
        Assert.StartsWith(ICardImageStore.RoutePrefix + "/", direct);
        Assert.DoesNotContain("images.test", direct);
    }

    [Fact]
    public async Task AProxiedImageIsFetchedThroughTheTrustedProxyUnderAnOpaqueKey()
    {
        // Arrange
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromMinutes(10)));
        using var cache = Cache(transport, new FakeTimeProvider(),
            new CardImagePolicy(["images.test"], new Uri("https://proxy.test/img")));

        // Act
        var proxied = await cache.LoadAsync(Owner, new Uri("https://images.test/b.png"), default);

        // Assert
        Assert.Equal(["https://proxy.test/img?url=https%3A%2F%2Fimages.test%2Fb.png"], transport.Requests.Select(uri => uri.AbsoluteUri));
        Assert.StartsWith(ICardImageStore.RoutePrefix + "/", proxied);
    }

    [Theory]
    [InlineData("https://other.test/b.png", false)]
    [InlineData("https://images.test/a.png", true)]
    public async Task UnapprovedHostsAndABlockAllPolicyAreNotFetched(string source, bool blockAll)
    {
        // Arrange
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromMinutes(10)));
        using var cache = Cache(transport, new FakeTimeProvider(), blockAll
            ? CardImagePolicy.BlockAll
            : new CardImagePolicy(["images.test"], new Uri("https://proxy.test/img")));

        // Act
        var url = await cache.LoadAsync(Owner, new Uri(source), default);

        // Assert
        Assert.Null(url);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task TheOwnerReadsTheBytesAndTypeOfItsCachedImage()
    {
        // Arrange
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromMinutes(10)));
        using var cache = Cache(transport, new FakeTimeProvider(), new CardImagePolicy(["images.test"]));
        var url = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);

        // Act
        var image = cache.Read(Key(url), Owner);

        // Assert
        var cached = Assert.IsType<CardImageCache.CachedImage>(image);
        Assert.Equal(Png, cached.Bytes);
        Assert.Equal("image/png", cached.ContentType);
    }

    [Fact]
    public async Task AnotherOwnerCannotReadACachedImage()
    {
        // Arrange
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromMinutes(10)));
        using var cache = Cache(transport, new FakeTimeProvider(), new CardImagePolicy(["images.test"]));
        var url = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);

        // Act
        var image = cache.Read(Key(url), Guid.NewGuid());

        // Assert
        Assert.Null(image);
    }

    [Fact]
    public async Task AnotherOwnerFetchesItsOwnCopyUnderADifferentKey()
    {
        // Arrange
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromMinutes(10)));
        using var cache = Cache(transport, new FakeTimeProvider(), new CardImagePolicy(["images.test"]));
        var direct = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);

        // Act
        var other = await cache.LoadAsync(Guid.NewGuid(), new Uri("https://images.test/a.png"), default);

        // Assert
        Assert.NotEqual(direct, other);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Fact]
    public async Task AnExpiredImageCanNoLongerBeReadUnderItsOldKey()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromMinutes(10)));
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"]));
        var direct = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);
        await cache.LoadAsync(Guid.NewGuid(), new Uri("https://images.test/a.png"), default);
        clock.Advance(TimeSpan.FromMinutes(11));

        // Act
        var expired = cache.Read(Key(direct), Owner);

        // Assert
        Assert.Null(expired);
    }

    [Fact]
    public async Task AnExpiredImageIsFetchedAgainUnderANewKey()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: TimeSpan.FromMinutes(10)));
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"]));
        var direct = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);
        clock.Advance(TimeSpan.FromMinutes(11));

        // Act
        var reloaded = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);

        // Assert
        Assert.NotEqual(direct, reloaded);
        Assert.Equal(2, transport.Requests.Count);
    }

    public static TheoryData<string> Rejected => ["redirect", "status", "html", "svg", "too-large", "no-store", "no-cache", "max-age=0"];

    [Theory]
    [MemberData(nameof(Rejected))]
    public async Task IneligibleResponsesAreNotCachedOrRetriedImmediately(string kind)
    {
        // Arrange
        var transport = Ineligible(kind);
        using var cache = Cache(transport, new FakeTimeProvider(), new CardImagePolicy(["images.test"]));
        var source = new Uri("https://images.test/a.png");
        var first = await cache.LoadAsync(Owner, source, default);

        // Act
        var second = await cache.LoadAsync(Owner, source, default);

        // Assert
        Assert.Null(first);
        Assert.Null(second);
        Assert.Single(transport.Requests);
    }

    [Theory]
    [MemberData(nameof(Rejected))]
    public async Task IneligibleResponsesAreRetriedAfterTheFailureLifetime(string kind)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var transport = Ineligible(kind);
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"]));
        var source = new Uri("https://images.test/a.png");
        await cache.LoadAsync(Owner, source, default);
        clock.Advance(CardImageCache.FailureLifetime + TimeSpan.FromSeconds(1));

        // Act
        var retried = await cache.LoadAsync(Owner, source, default);

        // Assert
        Assert.Null(retried);
        Assert.Equal(2, transport.Requests.Count);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(600)]
    public async Task ShortMaxAgeIsAnUpperBoundOnReuse(int maxAgeSeconds)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        var maxAge = TimeSpan.FromSeconds(maxAgeSeconds);
        var transport = new Transport(_ => Image(Png, "image/png", maxAge: maxAge));
        using var cache = Cache(transport, clock, new CardImagePolicy(["images.test"]));
        var url = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);
        clock.Advance(maxAge + TimeSpan.FromSeconds(1));

        // Act
        var image = cache.Read(Key(url), Owner);

        // Assert
        Assert.Null(image);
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
    public async Task TheCacheDoesNotLoadImagesFromNonPublicDestinations()
    {
        // Arrange
        using var client = new HttpClient(CardImageCache.CreateHandler(trustedProxy: null));
        using var cache = new CardImageCache(client, new CardImagePolicy(["127.0.0.1"]), TimeProvider.System,
            NullLogger<CardImageCache>.Instance);

        // Act
        var url = await cache.LoadAsync(Owner, new Uri("https://127.0.0.1/a.png"), default);

        // Assert
        Assert.Null(url);
    }

    [Fact]
    public async Task TheTransportRefusesNonPublicDestinations()
    {
        // Arrange
        using var client = new HttpClient(CardImageCache.CreateHandler(trustedProxy: null));

        // Act
        var error = await Record.ExceptionAsync(() => client.GetAsync("https://127.0.0.1/a.png"));

        // Assert
        var ex = Assert.IsType<HttpRequestException>(error);
        Assert.IsType<DestinationBlockedException>(ex.InnerException);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    public async Task AnonymousAndNonOwnerRequestsForACachedImageAreRejected(bool signedIn, HttpStatusCode expected)
    {
        // Arrange
        await using var server = await ServeAsync();
        using var client = signedIn ? await SignInAsync(server.App, owner: false) : server.App.GetTestClient();

        // Act
        using var response = await client.GetAsync(server.Url);

        // Assert
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task AnotherOwnerGetsAnEmptyNotFoundForACachedImage()
    {
        // Arrange
        await using var server = await ServeAsync();
        using var otherOwner = await SignInAsync(server.App, owner: true);

        // Act
        using var response = await otherOwner.GetAsync(server.Url);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task TheOwnerReadsItsCachedImageWithPrivateNoSniffHeaders()
    {
        // Arrange
        await using var server = await ServeAsync();
        using var client = await SignInAsync(server.App, owner: true, Owner);

        // Act
        using var hit = await client.GetAsync(server.Url);

        // Assert
        Assert.Equal(HttpStatusCode.OK, hit.StatusCode);
        Assert.Equal("image/png", hit.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await hit.Content.ReadAsByteArrayAsync());
        Assert.True(hit.Headers.CacheControl?.Private);
        Assert.Equal("nosniff", Assert.Single(hit.Headers.GetValues("X-Content-Type-Options")));
    }

    [Fact]
    public async Task AnUnknownCardImageKeyIsNotFoundAndNotStored()
    {
        // Arrange
        await using var server = await ServeAsync();
        using var client = await SignInAsync(server.App, owner: true, Owner);

        // Act
        using var missing = await client.GetAsync($"{ICardImageStore.RoutePrefix}/{Guid.NewGuid():D}");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.True(missing.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task AMalformedCardImageKeyIsNotFound()
    {
        // Arrange
        await using var server = await ServeAsync();
        using var client = await SignInAsync(server.App, owner: true, Owner);

        // Act
        using var malformed = await client.GetAsync($"{ICardImageStore.RoutePrefix}/https%3A%2F%2Fimages.test%2Fa.png");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
    }

    private static async Task<Server> ServeAsync()
    {
        var cache = Cache(new Transport(_ => Image(Png, "image/png")), TimeProvider.System, new CardImagePolicy(["images.test"]));
        try
        {
            var url = await cache.LoadAsync(Owner, new Uri("https://images.test/a.png"), default);
            return new Server(cache, await StartAsync(cache), url!);
        }
        catch
        {
            cache.Dispose();
            throw;
        }
    }

    private sealed record Server(CardImageCache Cache, WebApplication App, string Url) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            Cache.Dispose();
        }
    }

    private static Transport Ineligible(string kind) => new(_ => kind switch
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
