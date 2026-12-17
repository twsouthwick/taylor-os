using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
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
        var options = CreateOptions();
        var context = CreateContext(options, Issuer,
            [new Claim("sub", "provider-subject"), new Claim("email", "shared@example.test"),
             new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, "administrator")]);

        await options.Events.TokenValidated(context);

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
        var options = CreateOptions();
        var context = CreateContext(options, issuer, subjects.Select(subject => new Claim("sub", subject)));

        await options.Events.TokenValidated(context);

        Assert.NotNull(context.Result?.Failure);
        Assert.Null(OwnerIdentity.GetOwnerId(context.Principal!));
    }

    [Fact]
    public async Task ProtocolFailureIsForbiddenWithoutReturningProviderDetails()
    {
        var options = CreateOptions();
        using var services = new ServiceCollection()
            .AddSingleton<ILogger<OidcSignIn>>(NullLogger<OidcSignIn>.Instance).BuildServiceProvider();
        using var responseBody = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Response.Body = responseBody;
        var context = new RemoteFailureContext(http, Scheme, options, new SecurityTokenInvalidIssuerException("provider details"));

        await options.Events.RemoteFailure(context);

        Assert.True(context.Result?.Handled);
        Assert.Equal(StatusCodes.Status403Forbidden, http.Response.StatusCode);
        responseBody.Position = 0;
        using var body = new StreamReader(responseBody);
        Assert.Equal("Taylor OS could not verify this sign-in.", await body.ReadToEndAsync());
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
