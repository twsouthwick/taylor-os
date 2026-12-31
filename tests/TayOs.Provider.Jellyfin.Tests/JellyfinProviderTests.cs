using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Media;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.Jellyfin.Tests;

[Trait("Category", "Unit")]
public sealed class JellyfinProviderTests
{
    private const string Server = "https://media.example.test/jellyfin";
    private const string Username = "synthetic-viewer";
    private const string Password = " synthetic-sign-in ";
    private const string Token = "synthetic-token";
    private const string ServerId = "481bad4b1636438788693b538dd4fb10";
    private const string UserId = "b33f1674-ac25-4637-8785-ef072672d412";

    [Fact]
    public async Task ExchangesThePasswordForAnAuthorizationTokenWithoutSavingSignInFields()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        using var client = Client(provider.Validate(Fields())!, async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"{Server}/Users/AuthenticateByName", request.RequestUri!.AbsoluteUri);
            Assert.Equal("MediaBrowser", request.Headers.Authorization?.Scheme);
            Assert.Matches("DeviceId=\"[a-f0-9]{32}\"", request.Headers.Authorization!.Parameter!);
            Assert.DoesNotContain("Token=", request.Headers.Authorization.Parameter);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(Username, payload.GetProperty("username").GetString());
            Assert.Equal(Password, payload.GetProperty("pw").GetString());
            return Json(new { AccessToken = Token });
        });

        // Act
        var saved = await provider.ExchangeAsync(client, Fields(), default);

        // Assert
        var credential = Assert.IsType<ServerAccountCredential>(saved);
        Assert.Equal($"{Server}/", credential.Address.AbsoluteUri);
        Assert.Contains($"Token=\"{Token}\"", credential.Authorization);
        Assert.DoesNotContain(Username, credential.Authorization);
        Assert.DoesNotContain(Password.Trim(), credential.Authorization);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(null)]
    public async Task VerifiesTheTokenAndRequiresAnExplicitDecisionForAdministrators(bool? isAdministrator)
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(SavedToken(), (request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"{Server}/Users/Me", request.RequestUri!.AbsoluteUri);
            Assert.Contains($"Token=\"{Token}\"", request.Headers.Authorization?.Parameter);
            Assert.Null(request.Content);
            return Task.FromResult(Json(new { Id = UserId, ServerId, Policy = new { IsAdministrator = isAdministrator } }));
        });

        // Act
        var decision = await Provider(host).CheckAsync(client, MediaAccountAccess.Read, default);

        // Assert
        if (isAdministrator is null)
        {
            Assert.Null(decision);
            return;
        }

        ProviderAccount profile;
        if (isAdministrator.Value)
        {
            var confirm = Assert.IsType<CredentialVerification.Confirm>(decision);
            Assert.Contains("isn't limited to read access", confirm.Warning);
            Assert.DoesNotContain(Token, confirm.Warning);
            profile = confirm.Profile;
        }
        else
        {
            profile = Assert.IsType<CredentialVerification.Accepted>(decision).Profile;
        }

        Assert.Equal(new ProviderAccount($"{ServerId}:{Guid.Parse(UserId):N}", "Jellyfin"), profile);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AccountProviderFailure.Transient)]
    public async Task RejectedSignInRequiresNewCredentialsButServerDowntimeIsTemporary(
        HttpStatusCode status, AccountProviderFailure expected)
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        using var client = Client(provider.Validate(Fields())!,
            (_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(Password) }));

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(
            () => provider.ExchangeAsync(client, Fields(), default));

        // Assert
        Assert.Equal(expected, failure.Failure);
        Assert.DoesNotContain(Password.Trim(), failure.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAJellyfinRowGetsAConnectionCheck(bool ownRow)
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(SavedToken(), (_, _) => Task.FromResult(CurrentUser()));

        // Act
        var account = await BindAsync(host, client, ownRow);

        // Assert
        Assert.Equal(ownRow, account.Features.Get<ICredentialConnectionCheck>() is not null);
    }

    [Fact]
    public async Task CheckingASavedTokenReadsTheCurrentUser()
    {
        // Arrange
        await using var host = CreateHost();
        var requests = new List<string>();
        using var client = Client(SavedToken(), (request, _) =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(CurrentUser());
        });
        var check = (await BindAsync(host, client)).Features.GetRequiredFeature<ICredentialConnectionCheck>();

        // Act
        var ok = await check.CheckAsync(default);

        // Assert
        Assert.True(ok);
        Assert.Equal(["GET /jellyfin/Users/Me"], requests);
    }

    [Fact]
    public async Task CheckingARejectedSavedTokenRequiresSigningInAgain()
    {
        // Arrange
        await using var host = CreateHost();
        using var client = Client(SavedToken(), (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var check = (await BindAsync(host, client)).Features.GetRequiredFeature<ICredentialConnectionCheck>();

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(() => check.CheckAsync(default));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, failure.Failure);
    }

    private static ProviderAccountTestHost CreateHost() => new(builder => builder.AddJellyfin());

    private static ICredentialAccountExchange Provider(ProviderAccountTestHost host) =>
        Assert.IsAssignableFrom<ICredentialAccountExchange>(host.Services.GetRequiredKeyedService<IAccountProvider>("jellyfin"));

    private static Task<IConnectedAccount> BindAsync(ProviderAccountTestHost host, HttpClient client, bool ownRow = true) =>
        host.BindCredentialAsync("jellyfin", new($"{ServerId}:{Guid.Parse(UserId):N}", "Jellyfin"), SavedToken(), client,
            MediaAccountAccess.Read, ownRow);

    private static HttpResponseMessage CurrentUser() =>
        Json(new { Id = UserId, ServerId, Policy = new { IsAdministrator = false } });

    private static Dictionary<string, string> Fields() => new()
    {
        ["server"] = Server,
        ["username"] = Username,
        ["password"] = Password
    };

    private static ServerAccountCredential SavedToken() => new(new Uri($"{Server}/"), $"MediaBrowser Token=\"{Token}\"");

    private static HttpClient Client(ServerAccountCredential credential,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) =>
        new(new FakeServer(respond))
        {
            BaseAddress = credential.Address,
            DefaultRequestHeaders = { Authorization = AuthenticationHeaderValue.Parse(credential.Authorization!) }
        };

    private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    private sealed class FakeServer(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => respond(request, ct);
    }
}
