using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Time.Testing;
using TayOs.Providers.Microsoft;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class DelegatedTokenRefresherTests
{
    private static readonly AccountProviderRegistration Registration = new(
        new AccountProviderKind("synthetic-provider", "Test provider"),
        "synthetic-client", "synthetic+secret&value",
        "https://provider.invalid/authorize", "https://provider.invalid/configured/token",
        "https://provider.invalid/userinfo", ["offline_access"], new Dictionary<string, string>());

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly DelegatedTokenRefresher _refresher = new();

    private DelegatedTokens ExistingTokens =>
        new("original-access", "original+refresh&value", _time.GetUtcNow().AddMinutes(-1), Registration.ClientId);

    [Fact]
    public async Task RefreshUsesTheRefreshGrantAndMapsRejectionToReconnect()
    {
        var registration = Registration with { Kind = GraphAccountProvider.ProviderKind };
        var tokens = ExistingTokens;
        var status = HttpStatusCode.OK;
        using var client = new HttpClient(new StubTransport(async (request, ct) =>
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(("refresh_token", tokens.RefreshToken, tokens.ClientId),
                (form["grant_type"].ToString(), form["refresh_token"].ToString(), form["client_id"].ToString()));
            return JsonResponse(status, status == HttpStatusCode.OK
                ? """{"access_token":"new-access","token_type":"Bearer","expires_in":3600}"""
                : """{"error":"invalid_grant"}""");
        }));
        var now = _time.GetUtcNow();

        var refreshed = await _refresher.RefreshAsync(client, registration, tokens, now, default);
        Assert.Equal(("new-access", tokens.RefreshToken, now.AddHours(1)),
            (refreshed.AccessToken, refreshed.RefreshToken, refreshed.ExpiresAtUtc));

        status = HttpStatusCode.BadRequest;
        var rejected = await Assert.ThrowsAsync<AccountProviderException>(() =>
            _refresher.RefreshAsync(client, registration, tokens, now, default));
        Assert.Equal(AccountProviderFailure.ReconnectRequired, rejected.Failure);
        var wrongClient = await Assert.ThrowsAsync<AccountProviderException>(() =>
            _refresher.RefreshAsync(client, registration, tokens with { ClientId = "previous" }, now, default));
        Assert.Equal(AccountProviderFailure.ReconnectRequired, wrongClient.Failure);
    }

    [Theory]
    [InlineData("""{"access_token":"issued-access","expires_in":3600,"token_type":"Bearer"}""", null)]
    [InlineData("""{"access_token":"issued-access","expires_in":"3600","token_type":"bearer","refresh_token":"rotated-refresh"}""", "rotated-refresh")]
    public async Task PostsRefreshFormAndAppliesProviderTokens(string body, string? rotatedRefreshToken)
    {
        var tokens = ExistingTokens;
        var requests = 0;
        using var client = new HttpClient(new StubTransport(async (request, ct) =>
        {
            requests++;
            Assert.Equal(Registration.TokenEndpoint, request.RequestUri?.AbsoluteUri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.Equal("application/json", Assert.Single(request.Headers.Accept).MediaType);
            var content = Assert.IsAssignableFrom<HttpContent>(request.Content);
            Assert.Equal("application/x-www-form-urlencoded", content.Headers.ContentType?.MediaType);
            var form = QueryHelpers.ParseQuery(await content.ReadAsStringAsync(ct));
            Assert.Equal(4, form.Count);
            Assert.Equal("refresh_token", Assert.Single(form["grant_type"]));
            Assert.Equal(Registration.ClientId, Assert.Single(form["client_id"]));
            Assert.Equal(Registration.ClientSecret, Assert.Single(form["client_secret"]));
            Assert.Equal(tokens.RefreshToken, Assert.Single(form["refresh_token"]));
            return JsonResponse(HttpStatusCode.OK, body);
        }));

        var now = _time.GetUtcNow();
        var refreshed = await _refresher.RefreshAsync(client, Registration, tokens, now, default);

        Assert.Equal(1, requests);
        Assert.Equal("issued-access", refreshed.AccessToken);
        Assert.Equal(rotatedRefreshToken ?? tokens.RefreshToken, refreshed.RefreshToken);
        Assert.Equal(now.AddHours(1), refreshed.ExpiresAtUtc);
        Assert.Equal(tokens.ClientId, refreshed.ClientId);
    }

    [Fact]
    public async Task RequiresReconnectWithoutSendingRequestWhenClientRegistrationChanges()
    {
        var tokens = ExistingTokens with { ClientId = "different-client" };
        using var client = new HttpClient(new StubTransport((_, _) =>
            throw new InvalidOperationException("A mismatched client registration must not send a request.")));

        await AssertFailureAsync(client, tokens, AccountProviderFailure.ReconnectRequired);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, nameof(AccountProviderFailure.ReconnectRequired))]
    [InlineData(HttpStatusCode.Unauthorized, nameof(AccountProviderFailure.ReconnectRequired))]
    [InlineData(HttpStatusCode.TooManyRequests, nameof(AccountProviderFailure.Throttled))]
    [InlineData(HttpStatusCode.ServiceUnavailable, nameof(AccountProviderFailure.Transient))]
    public async Task ClassifiesUnsuccessfulResponsesWithoutExposingProviderDiagnostics(
        HttpStatusCode status, string expectedFailure)
    {
        var tokens = ExistingTokens;
        using var client = new HttpClient(new StubTransport((_, _) => Task.FromResult(JsonResponse(status,
            $$"""{"error":"invalid_grant","error_description":"{{tokens.AccessToken}} {{tokens.RefreshToken}} {{Registration.ClientSecret}}"}"""))));

        await AssertFailureAsync(client, tokens, Enum.Parse<AccountProviderFailure>(expectedFailure));
    }

    [Theory]
    [InlineData("""{"expires_in":3600,"token_type":"Bearer"}""", "$.access_token")]
    [InlineData("""{"access_token":"issued-access\ninvalid","expires_in":3600,"token_type":"Bearer"}""", "$.access_token")]
    [InlineData("""{"access_token":"issued-access","token_type":"Bearer"}""", "$.expires_in")]
    [InlineData("""{"access_token":"issued-access","expires_in":0,"token_type":"Bearer"}""", "$.expires_in")]
    [InlineData("""{"access_token":"issued-access","expires_in":"not-a-number","token_type":"Bearer"}""", "$.expires_in")]
    [InlineData("""{"access_token":"issued-access","expires_in":3600}""", "$.token_type")]
    [InlineData("""{"access_token":"issued-access","expires_in":3600,"token_type":"Basic"}""", "$.token_type")]
    public async Task InvalidSuccessfulResponseRequiresReconnectAndReportsOnlyTheField(string body, string path)
    {
        var tokens = ExistingTokens;
        using var client = new HttpClient(new StubTransport((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, body))));

        await AssertFailureAsync(client, tokens, AccountProviderFailure.ReconnectRequired, path);
    }

    [Fact]
    public async Task CallerCancellationReachesTheTransportAndIsNotTranslated()
    {
        using var cancellation = new CancellationTokenSource();
        using var client = new HttpClient(new StubTransport((_, ct) =>
        {
            cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The transport did not observe caller cancellation.");
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _refresher.RefreshAsync(client, Registration, ExistingTokens, _time.GetUtcNow(), cancellation.Token));
    }

    private async Task AssertFailureAsync(HttpClient client, DelegatedTokens tokens, AccountProviderFailure expectedFailure,
        string? expectedPath = null)
    {
        var error = await Assert.ThrowsAsync<AccountProviderException>(() =>
            _refresher.RefreshAsync(client, Registration, tokens, _time.GetUtcNow(), default));
        Assert.Equal(expectedFailure, error.Failure);
        Assert.Equal(expectedPath, error.InvalidTokenResponsePath);
        var diagnostic = error.ToString();
        Assert.DoesNotContain(tokens.AccessToken, diagnostic);
        Assert.DoesNotContain(tokens.RefreshToken, diagnostic);
        Assert.DoesNotContain(Registration.ClientSecret, diagnostic);
        Assert.DoesNotContain("issued-access", diagnostic);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
