using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.WebUtilities;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class EmailProviderTests
{
    [Fact]
    public async Task ProviderAdapterPostsPkceAndAuthenticatesOnlyTheUserInfoRequest()
    {
        var adapter = new GraphAccountProvider(TimeProvider.System);
        const string tokenUrl = "https://provider.invalid/token";
        const string userInfoUrl = "https://provider.invalid/userinfo";
        const string callback = "https://accounts.example.test/auth/accounts/graph/callback";
        using var client = new HttpClient(new StubTransport(async (request, ct) =>
        {
            if (request.RequestUri?.AbsoluteUri == tokenUrl)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Null(request.Headers.Authorization);
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
                Assert.Equal(callback, form["redirect_uri"].ToString());
                Assert.Equal("authorization_code", form["grant_type"].ToString());
                Assert.Equal("synthetic-secret", form["client_secret"].ToString());
                Assert.Equal("synthetic-verifier", form[OAuthConstants.CodeVerifierKey].ToString());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"synthetic-access","refresh_token":"synthetic-refresh","token_type":"Bearer","expires_in":3600}""")
                };
            }

            Assert.Equal(userInfoUrl, request.RequestUri?.AbsoluteUri);
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal("synthetic-access", request.Headers.Authorization?.Parameter);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"sub":"stable-subject","email":"display@example.test"}""")
            };
        }));
        var owner = Guid.NewGuid();
        var properties = new AuthenticationProperties();
        properties.Items[OAuthConstants.CodeVerifierKey] = "synthetic-verifier";
        using var tokens = await adapter.ExchangeCodeAsync(owner, client,
            new OAuthOptions { ClientId = "synthetic-client", ClientSecret = "synthetic-secret", TokenEndpoint = tokenUrl },
            new OAuthCodeExchangeContext(properties, "synthetic-code", callback), default);
        Assert.Null(tokens.Error);
        Assert.Equal("synthetic-refresh", tokens.RefreshToken);
        Assert.Equal("3600", tokens.ExpiresIn);
        var account = await adapter.GetUserInfoAsync(owner, client, userInfoUrl, tokens.AccessToken!, default);
        Assert.Equal(new ProviderAccount("stable-subject", "display@example.test"), account);
    }

    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
