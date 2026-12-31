using System.Buffers.Text;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Images;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AccountImageEndpointTests
{
    private static readonly AccountImageReference Photo = new("photos", new ImageRef("asset-1", ImageVariant.Preview), "A beach");

    [Fact]
    public async Task TheOwnerGetsAStrippedPrivateImageWithRestrictiveHeaders()
    {
        // Arrange
        var owner = new User(Guid.NewGuid());
        var images = owner.Connect("photos", AccountImageCacheTests.Jpeg("Exif\0\0GPS"));
        await using var app = await StartAsync(owner);
        var url = await owner.LinkAsync(app, Photo);
        using var client = await SignInAsync(app, owner.Id);

        // Act
        using var response = await client.GetAsync(url);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("/images/v1.", url);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("GPS", Encoding.Latin1.GetString(await response.Content.ReadAsByteArrayAsync()));
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Equal(TimeSpan.FromDays(1), response.Headers.CacheControl?.MaxAge);
        Assert.False(response.Headers.CacheControl?.Public);
        Assert.Null(response.Headers.CacheControl?.SharedMaxAge);
        Assert.Empty(response.Headers.CacheControl!.Extensions);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("default-src 'none'; sandbox", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Resource-Policy")));
        Assert.Equal(["Cookie"], response.Headers.Vary);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal($"\"{Base64Url.EncodeToString(SHA256.HashData(bytes))}\"", response.Headers.ETag?.Tag);
        Assert.Equal([Photo.Image], images.Opened);
    }

    [Fact]
    public async Task AnotherOwnerWithTheSameAliasGetsTheSameNotFoundAsAnUnknownHandle()
    {
        // Arrange
        var owner = new User(Guid.NewGuid());
        owner.Connect("photos", AccountImageCacheTests.Jpeg());
        var other = new User(Guid.NewGuid());
        var otherImages = other.Connect("photos", AccountImageCacheTests.Jpeg());
        await using var app = await StartAsync(owner, other);
        var url = await owner.LinkAsync(app, Photo);
        using var client = await SignInAsync(app, other.Id);

        // Act
        using var response = await client.GetAsync(url);
        using var unknown = await client.GetAsync("/images/v1.1.t.cGhvdG9z.YQ.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await response.Content.ReadAsStringAsync());
        Assert.Empty(otherImages.Opened);
    }

    [Fact]
    public async Task AReconnectInvalidatesEarlierHandles()
    {
        // Arrange
        var owner = new User(Guid.NewGuid());
        var images = owner.Connect("photos", AccountImageCacheTests.Jpeg());
        await using var app = await StartAsync(owner);
        var url = await owner.LinkAsync(app, Photo);
        using var client = await SignInAsync(app, owner.Id);
        owner.Connect("photos", AccountImageCacheTests.Jpeg());

        // Act
        using var response = await client.GetAsync(url);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(images.Opened);
    }

    [Fact]
    public async Task AnSvgFromTheAccountIsNotServed()
    {
        // Arrange
        var owner = new User(Guid.NewGuid());
        owner.Connect("photos", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray(), "image/svg+xml");
        await using var app = await StartAsync(owner);
        var url = await owner.LinkAsync(app, Photo);
        using var client = await SignInAsync(app, owner.Id);

        // Act
        using var response = await client.GetAsync(url);

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task AnAnonymousRequestIsUnauthorized()
    {
        // Arrange
        var owner = new User(Guid.NewGuid());
        owner.Connect("photos", AccountImageCacheTests.Jpeg());
        await using var app = await StartAsync(owner);
        var url = await owner.LinkAsync(app, Photo);
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync(url);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<WebApplication> StartAsync(params User[] users)
    {
        const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton<IImageHandleKeyStore, FakeImageHandleKeyStore>();
        builder.Services.AddSingleton<ImageHandleKeyRing>();
        builder.Services.AddSingleton<AccountImageHandles>();
        builder.Services.AddSingleton<AccountImageCache>();
        builder.Services.AddAuthentication(scheme).AddCookie(options => options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        });
        builder.Services.AddAuthorizationBuilder().AddPolicy(OwnerIdentity.Policy,
            policy => policy.RequireAuthenticatedUser().RequireAssertion(context => OwnerIdentity.GetOwnerId(context.User) is not null));
        var app = builder.Build();
        app.UseAuthentication();
        app.Use(async (context, next) =>
        {
            if (OwnerIdentity.GetOwnerId(context.User) is { } id && users.FirstOrDefault(user => user.Id == id) is { } user)
                context.Features.Set<ITayOsUser>(user);
            await next(context);
        });
        app.UseAuthorization();
        app.MapAccountImages();
        app.MapGet("/test/sign-in/{owner:guid}", (Guid owner, HttpContext context) => context.SignInAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], scheme))));
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpClient> SignInAsync(WebApplication app, Guid owner)
    {
        var client = app.GetTestClient();
        using var response = await client.GetAsync($"/test/sign-in/{owner}");
        response.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("Cookie", Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';')[0]);
        return client;
    }

    private sealed class User : ITayOsUser, IUserAccountGrants, IUserChanges
    {
        private readonly Dictionary<string, (Guid Revision, Images Images)> _accounts = new(StringComparer.Ordinal);

        public User(Guid id)
        {
            Id = id;
            Features.Set<IUserAccountGrants>(this);
            Features.Set<IUserChanges>(this);
        }

        public Guid Id { get; }
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken { get; } = NullChangeToken.Singleton;

        public Images Connect(string alias, byte[] bytes, string contentType = "image/jpeg")
        {
            var images = new Images(bytes, contentType);
            _accounts[alias] = (Guid.NewGuid(), images);
            return images;
        }

        public Task<string?> LinkAsync(WebApplication app, AccountImageReference image) =>
            new AccountImageLinks(this, app.Services.GetRequiredService<AccountImageHandles>()).GetUrlAsync(image, default).AsTask();

        public Task<Guid?> ReadRevisionAsync<TFeature>(string alias, CancellationToken ct) where TFeature : class =>
            Task.FromResult(typeof(TFeature) == typeof(IAccountImageFeature) && _accounts.TryGetValue(alias, out var account)
                ? account.Revision : (Guid?)null);

        public Task<(IConnectedAccount? Account, AccountGrantBindingStatus Status)> BindAsync(string alias, Guid revision,
            CancellationToken ct) =>
            Task.FromResult<(IConnectedAccount?, AccountGrantBindingStatus)>(
                _accounts.TryGetValue(alias, out var account) && account.Revision == revision
                    ? (new Account(alias, account.Images), AccountGrantBindingStatus.Bound)
                    : (null, AccountGrantBindingStatus.GrantMissing));

        // Each test changes revisions directly, so links read the current one every time.
        public IChangeToken Watch(ChangeTopic topic) => new CancellationChangeToken(new CancellationToken(true));
    }

    private sealed class Account : IConnectedAccount
    {
        public Account(string alias, Images images)
        {
            Alias = alias;
            Features.Set<IAccountImageFeature>(images);
        }

        public string Alias { get; }
        public AccountProviderKind Provider { get; } = new("synthetic", "Synthetic");
        public string DisplayName => "Synthetic";
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken { get; } = NullChangeToken.Singleton;
    }

    private sealed class Images(byte[] bytes, string contentType) : IAccountImageFeature
    {
        public List<ImageRef> Opened { get; } = [];

        public Task<AccountImageContent?> OpenAsync(ImageRef image, CancellationToken ct)
        {
            lock (Opened)
                Opened.Add(image);
            return Task.FromResult<AccountImageContent?>(new(new MemoryStream(bytes), contentType));
        }
    }
}
