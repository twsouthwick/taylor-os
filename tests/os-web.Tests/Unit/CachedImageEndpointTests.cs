using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class CachedImageEndpointTests
{
    private const string Prefix = "/test/provider/images";
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00];

    [Fact]
    public async Task OnlyAnAuthenticatedOwnerCanReadAProvidersImages()
    {
        var images = new Images();
        var key = images.Add(new(Jpeg, "image/jpeg"));
        await using var app = await StartAsync(images);

        using var anonymous = app.GetTestClient();
        using var anonymousResponse = await anonymous.GetAsync($"{Prefix}/{key:D}");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);
        using var nonOwner = await SignInAsync(app, owner: false);
        using var nonOwnerResponse = await nonOwner.GetAsync($"{Prefix}/{key:D}");
        Assert.Equal(HttpStatusCode.Forbidden, nonOwnerResponse.StatusCode);
        Assert.Empty(images.Reads);

        using var client = await SignInAsync(app, owner: true);
        using var hit = await client.GetAsync($"{Prefix}/{key:D}");
        Assert.Equal(HttpStatusCode.OK, hit.StatusCode);
        Assert.Equal("image/jpeg", hit.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Jpeg, await hit.Content.ReadAsByteArrayAsync());
        Assert.True(hit.Headers.CacheControl?.Private);
        Assert.True(hit.Headers.CacheControl?.NoCache);
        Assert.Equal("nosniff", Assert.Single(hit.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("default-src 'none'; sandbox", Assert.Single(hit.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task UnknownKeysAndBytesThatDoNotSniffAsTheirTypeAreNotFound()
    {
        var images = new Images();
        var svg = images.Add(new("<svg/>"u8.ToArray(), "image/jpeg"));
        var mislabelled = images.Add(new(Jpeg, "image/png"));
        await using var app = await StartAsync(images);
        using var client = await SignInAsync(app, owner: true);

        foreach (var key in new[] { svg, mislabelled, Guid.NewGuid() })
        {
            using var response = await client.GetAsync($"{Prefix}/{key:D}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("relative/images")]
    [InlineData("/Upper/images")]
    [InlineData("/images/")]
    [InlineData("/images/{key}")]
    public async Task InvalidPrefixesAreRejected(string prefix)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(new Images(prefix)));
    }

    [Fact]
    public async Task DuplicatePrefixesAreRejected()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(new Images(), new Images()));
    }

    private static async Task<WebApplication> StartAsync(params Images[] readers)
    {
        const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        foreach (var reader in readers)
            builder.Services.AddSingleton<ICachedImageReader>(reader);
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
        try
        {
            app.MapCachedImages();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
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

    private sealed class Images(string prefix = Prefix) : ICachedImageReader
    {
        private readonly Dictionary<Guid, CachedImage> _images = [];

        public string RoutePrefix => prefix;
        public List<Guid> Reads { get; } = [];

        public Guid Add(CachedImage image)
        {
            var key = Guid.NewGuid();
            _images[key] = image;
            return key;
        }

        public CachedImage? Read(Guid key)
        {
            Reads.Add(key);
            return _images.GetValueOrDefault(key);
        }
    }
}
