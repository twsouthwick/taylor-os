using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components;
using TayOs.Services;
using TayOs.Weather;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class RadarImageEndpointTests
{
    [Theory]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    public async Task OnlyAnAuthenticatedOwnerCanReadTheCache(bool signedIn, HttpStatusCode expected)
    {
        // Arrange
        var images = Substitute.For<IRadarImageReader>();
        await using var app = await StartAsync(images);
        var key = Guid.NewGuid();
        using var client = signedIn ? await SignInAsync(app, owner: false) : app.GetTestClient();

        // Act
        using var response = await client.GetAsync(ImagePath(key));

        // Assert
        Assert.Equal(expected, response.StatusCode);
        Assert.Empty(images.ReceivedCalls());
    }

    [Fact]
    public async Task AnOwnerGetsAPrivateNoSniffPngWithAnETag()
    {
        // Arrange
        var images = Substitute.For<IRadarImageReader>();
        var key = Guid.NewGuid();
        images.ReadCachedPng(key).Returns(new ReadOnlyMemory<byte>(Png));
        await using var app = await StartAsync(images);
        using var client = await SignInAsync(app, owner: true);

        // Act
        using var hit = await client.GetAsync(ImagePath(key));

        // Assert
        Assert.Equal(HttpStatusCode.OK, hit.StatusCode);
        Assert.Equal("image/png", hit.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Png, await hit.Content.ReadAsByteArrayAsync());
        Assert.True(hit.Headers.CacheControl?.Private);
        Assert.True(hit.Headers.CacheControl?.NoCache);
        Assert.Equal("nosniff", Assert.Single(hit.Headers.GetValues("X-Content-Type-Options")));
        Assert.IsType<System.Net.Http.Headers.EntityTagHeaderValue>(hit.Headers.ETag);
    }

    [Fact]
    public async Task ARevalidationWithTheCurrentETagIsNotModified()
    {
        // Arrange
        var images = Substitute.For<IRadarImageReader>();
        var key = Guid.NewGuid();
        images.ReadCachedPng(key).Returns(new ReadOnlyMemory<byte>(Png));
        await using var app = await StartAsync(images);
        using var client = await RevalidatingClientAsync(app, key);

        // Act
        using var revalidated = await client.GetAsync(ImagePath(key));

        // Assert
        Assert.Equal(HttpStatusCode.NotModified, revalidated.StatusCode);
    }

    [Fact]
    public async Task ARevalidationAfterEvictionIsNotFoundAndNotStored()
    {
        // Arrange
        var images = Substitute.For<IRadarImageReader>();
        var key = Guid.NewGuid();
        images.ReadCachedPng(key).Returns(new ReadOnlyMemory<byte>(Png));
        await using var app = await StartAsync(images);
        using var client = await RevalidatingClientAsync(app, key);
        images.ReadCachedPng(key).Returns((ReadOnlyMemory<byte>?)null);

        // Act
        using var expired = await client.GetAsync(ImagePath(key));

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode);
        Assert.True(expired.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task AnUnknownKeyIsNotFoundWithAnEmptyBody()
    {
        // Arrange
        var images = Substitute.For<IRadarImageReader>();
        await using var app = await StartAsync(images);
        using var client = await SignInAsync(app, owner: true);
        var unknown = Guid.NewGuid();

        // Act
        using var missing = await client.GetAsync(ImagePath(unknown));

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty(await missing.Content.ReadAsByteArrayAsync());
        images.Received(1).ReadCachedPng(unknown);
    }

    [Fact]
    public async Task AMalformedKeyIsNotFoundWithoutReadingTheCache()
    {
        // Arrange
        var images = Substitute.For<IRadarImageReader>();
        await using var app = await StartAsync(images);
        using var client = await SignInAsync(app, owner: true);

        // Act
        using var malformed = await client.GetAsync($"{IRadarImageReader.RoutePrefix}/not-a-key");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
        Assert.Empty(images.ReceivedCalls());
    }

    private static readonly byte[] Png = [137, 80, 78, 71, 13, 10, 26, 10];

    private static async Task<HttpClient> RevalidatingClientAsync(WebApplication app, Guid key)
    {
        var client = await SignInAsync(app, owner: true);
        using var hit = await client.GetAsync(ImagePath(key));
        client.DefaultRequestHeaders.IfNoneMatch.Add(hit.Headers.ETag!);
        return client;
    }

    private static string ImagePath(Guid key) => $"{IRadarImageReader.RoutePrefix}/{key:D}";

    private static async Task<WebApplication> StartAsync(IRadarImageReader images)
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
        app.MapRadarImages();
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
