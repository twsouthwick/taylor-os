using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class OidcSignInTests
{
    private const string Issuer = "https://login.example.test/tenant";
    private const string WrongIssuer = "https://login.example.test/other-tenant";
    private const string ClientId = "synthetic-client";
    private static readonly AuthenticationScheme Scheme = new(OidcSignIn.OidcScheme, null, typeof(OpenIdConnectHandler));

    [Fact]
    public async Task ValidatedIdentityKeepsOnlySubjectAndEmailBeforeProvisioning()
    {
        // Arrange
        var options = CreateOptions();
        var context = CreateContext(options, Issuer,
            [new Claim("sub", "provider-subject"), new Claim("email", "shared@example.test"),
             new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, "administrator")]);

        // Act
        await options.Events.TokenValidated(context);

        // Assert
        Assert.Null(context.Result?.Failure);
        Assert.Equal("provider-subject", context.Principal!.FindFirst("sub")?.Value);
        Assert.Equal("shared@example.test", context.Principal.FindFirst("email")?.Value);
        Assert.Equal(2, context.Principal.Claims.Count());
        Assert.Null(OwnerIdentity.GetOwnerId(context.Principal));
    }

    [Theory]
    [InlineData(WrongIssuer, "provider-subject")]
    [InlineData(Issuer)]
    [InlineData(Issuer, "")]
    [InlineData(Issuer, "first", "second")]
    [InlineData(Issuer, "invalid\0subject")]
    public async Task TokenValidationRejectsUnexpectedIssuerOrAmbiguousSubject(string issuer, params string[] subjects)
    {
        // Arrange
        var options = CreateOptions();
        var context = CreateContext(options, issuer, subjects.Select(subject => new Claim("sub", subject)));

        // Act
        await options.Events.TokenValidated(context);

        // Assert
        Assert.NotNull(context.Result?.Failure);
        Assert.Null(OwnerIdentity.GetOwnerId(context.Principal!));
    }

    [Fact]
    public async Task ProtocolFailureIsForbiddenWithoutReturningProviderDetails()
    {
        // Arrange
        var options = CreateOptions();
        using var services = new ServiceCollection()
            .AddSingleton<ILogger<OidcSignIn>>(NullLogger<OidcSignIn>.Instance).BuildServiceProvider();
        using var responseBody = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Response.Body = responseBody;
        var context = new RemoteFailureContext(http, Scheme, options, new SecurityTokenInvalidIssuerException("provider details"));

        // Act
        await options.Events.RemoteFailure(context);

        // Assert
        Assert.True(context.Result?.Handled);
        Assert.Equal(StatusCodes.Status403Forbidden, http.Response.StatusCode);
        responseBody.Position = 0;
        using var body = new StreamReader(responseBody);
        Assert.Equal("Taylor OS could not verify this sign-in.", await body.ReadToEndAsync());
    }

    [Theory]
    [InlineData("/queue/jobs/7f3c?view=detail", "/queue/jobs/7f3c?view=detail")]
    [InlineData("%2Fagents%2Fruns%2F42%3Ftab%3Dlog", "/agents/runs/42?tab=log")]
    [InlineData("https://evil.example.test/steal", "/")]
    [InlineData("//evil.example.test/steal", "/")]
    [InlineData("/\\evil.example.test/steal", "/")]
    [InlineData("javascript:alert(1)", "/")]
    [InlineData("/auth/sign-in?ReturnUrl=%2F", "/")]
    [InlineData(null, "/")]
    public async Task SignInReturnsOnlyToSameOriginPaths(string? returnUrl, string expected)
    {
        // Arrange
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync(returnUrl is null ? "/auth/sign-in" : $"/auth/sign-in?ReturnUrl={returnUrl}");

        // Assert
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var challenge = QueryHelpers.ParseQuery(response.Headers.Location!.Query);
        Assert.Equal(expected, challenge["redirect"].ToString());
    }

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new OidcSignIn(Issuer, Issuer, ClientId, "synthetic"));
        builder.Services.AddAntiforgery();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, RecordingChallengeHandler>(OidcSignIn.OidcScheme, null);
        var app = builder.Build();
        OidcSignIn.MapEndpoints(app);
        await app.StartAsync();
        return app;
    }

    private sealed class RecordingChallengeHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.Redirect($"https://login.example.test/authorize?redirect={Uri.EscapeDataString(properties.RedirectUri ?? "")}");
            return Task.CompletedTask;
        }
    }

    private static OpenIdConnectOptions CreateOptions()
    {
        var options = new OpenIdConnectOptions();
        new OidcSignIn(Issuer, Issuer, ClientId, "synthetic").Configure(options);
        return options;
    }

    private static TokenValidatedContext CreateContext(OpenIdConnectOptions options, string issuer, IEnumerable<Claim> claims)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, OidcSignIn.OidcScheme));
        return new TokenValidatedContext(new DefaultHttpContext(), Scheme, options, principal, new AuthenticationProperties())
        {
            SecurityToken = new JwtSecurityToken(issuer: issuer)
        };
    }
}
