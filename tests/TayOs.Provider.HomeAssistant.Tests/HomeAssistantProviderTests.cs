using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Home;
using TayOs.Services;
using TayOs.Tasks;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.HomeAssistant.Tests;

[Trait("Category", "Unit")]
public sealed class HomeAssistantProviderTests
{
    private const string ProviderId = "homeassistant";
    private const string Server = "https://assistant.example.test/house";
    private const string Token = "synthetic-token-1";

    [Theory]
    [InlineData(CalendarAccountAccess.ReadId)]
    [InlineData(TasksAccountAccess.ReadId)]
    [InlineData(HomeAccountAccess.ReadId)]
    public async Task VerifiesOnlyTheStatusAndVersionWithTheSuppliedAuthenticatedClient(string area)
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        var credential = Assert.IsType<ServerAccountCredential>(provider.Validate(Fields(Server, Token)));
        var fake = new FakeServer();
        using var client = fake.Client(credential);

        // Act
        var result = await provider.CheckAsync(client, new(area), default);

        // Assert
        var profile = Assert.IsType<CredentialVerification.Accepted>(result).Profile;
        Assert.Equal("Home Assistant", profile.DisplayName);
        Assert.DoesNotContain("assistant.example.test", profile.Id);
        Assert.Equal([(HttpMethod.Get, "/house/api/", $"Bearer {Token}"),
            (HttpMethod.Get, "/house/api/config", $"Bearer {Token}")], fake.Requests);
    }

    [Fact]
    public async Task RotatingTheTokenKeepsTheIdentityForTheSameNormalizedAddress()
    {
        // Arrange
        await using var host = CreateHost();
        var provider = Provider(host);
        using var original = new FakeServer().Client(Assert.IsType<ServerAccountCredential>(provider.Validate(Fields(Server, Token))));
        var existing = await provider.VerifyAsync(original, HomeAccountAccess.Read, default);
        using var rotated = new FakeServer().Client(Assert.IsType<ServerAccountCredential>(
            provider.Validate(Fields("https://ASSISTANT.example.test:443/house/", "rotated-synthetic-token"))));

        // Act
        var updated = await provider.VerifyAsync(rotated, TasksAccountAccess.Read, default);

        // Assert
        Assert.NotNull(existing);
        Assert.NotNull(updated);
        Assert.Equal(existing.Id, updated.Id);
    }

    [Theory]
    [InlineData("https://assistant.example.test/?secret=1", Token)]
    [InlineData("https://user:secret@assistant.example.test/", Token)]
    [InlineData(Server, "synthetic\r\nheader")]
    public async Task RejectsAddressesAndTokensThatCannotSafelyBeSent(string server, string token)
    {
        // Arrange
        await using var host = CreateHost();

        // Act
        var credential = Provider(host).Validate(Fields(server, token));

        // Assert
        Assert.Null(credential);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ReportsAnUnavailableOrRestartingServerAsTransient(HttpStatusCode? status)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            Respond = _ => status is { } code ? new(code) : throw new AccountProviderException(AccountProviderFailure.Transient)
        };
        using var client = fake.Client(new(new Uri(Server + "/"), $"Bearer {Token}"));

        // Act
        var failure = await Assert.ThrowsAsync<AccountProviderException>(
            () => Provider(host).CheckAsync(client, HomeAccountAccess.Read, default));

        // Assert
        Assert.Equal(AccountProviderFailure.Transient, failure.Failure);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task ARejectedSubmittedTokenReturnsASafeReason()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer { Respond = _ => new(HttpStatusCode.Unauthorized) };
        using var client = fake.Client(new(new Uri(Server + "/"), $"Bearer {Token}"));

        // Act
        var result = await Provider(host).CheckAsync(client, HomeAccountAccess.Read, default);

        // Assert
        var reason = Assert.IsType<CredentialVerification.Refused>(result).Reason;
        Assert.Contains("rejected the access token", reason);
        Assert.DoesNotContain(Token, reason);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task DoesNotAcceptAHealthyStatusWithNoVersionInTheConfigResponse()
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer
        {
            Respond = path => path.EndsWith("/config", StringComparison.Ordinal) ? Json("""{"location_name":"Private"}""") : Status()
        };
        using var client = fake.Client(new(new Uri(Server + "/"), $"Bearer {Token}"));

        // Act
        var result = await Provider(host).CheckAsync(client, HomeAccountAccess.Read, default);

        // Assert
        Assert.Null(result);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(CalendarAccountAccess.WriteId)]
    [InlineData(TasksAccountAccess.WriteId)]
    public async Task DoesNotContactTheServerWithoutAnAllowedGrant(string? area)
    {
        // Arrange
        await using var host = CreateHost();
        var fake = new FakeServer();
        using var client = fake.Client(new(new Uri(Server + "/"), $"Bearer {Token}"));
        var access = area is null ? ConnectedAccountAccess.None : HomeAccountAccess.Read | new ConnectedAccountAccess(area);

        // Act
        var result = await Provider(host).CheckAsync(client, access, default);

        // Assert
        Assert.Null(result);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task SavingAccessDoesNotBindDataReadersOrAutomaticallyContactTheServer()
    {
        // Arrange
        await using var host = CreateHost();
        var credential = new ServerAccountCredential(new Uri(Server + "/"), $"Bearer {Token}");
        var fake = new FakeServer();
        using var client = fake.Client(credential);
        var access = CalendarAccountAccess.Read | TasksAccountAccess.Read | HomeAccountAccess.Read;

        // Act
        var account = await host.BindCredentialAsync(ProviderId, new("instance", "Home Assistant"), credential, client, access);

        // Assert
        Assert.Equal(access, account.Access);
        Assert.Null(account.Features.Get<ICalendarReadFeature>());
        Assert.Null(account.Features.Get<ITaskReadFeature>());
        Assert.Empty(fake.Requests);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task OnlyAnOwnedProviderRowWithSelectedAccessBindsTheSavedConnectionCheck(
        bool matchingProvider, bool selected, bool canCheck)
    {
        // Arrange
        await using var host = CreateHost();
        var credential = new ServerAccountCredential(new Uri(Server + "/"), $"Bearer {Token}");
        var fake = new FakeServer();
        using var client = fake.Client(credential);

        // Act
        var account = await host.BindCredentialAsync(ProviderId, new("instance", "Home Assistant"), credential, client,
            selected ? HomeAccountAccess.Read : ConnectedAccountAccess.None, matchingProvider: matchingProvider);

        // Assert
        Assert.Equal(canCheck, account.Features.Get<ICredentialConnectionCheck>() is not null);
        Assert.Empty(fake.Requests);
    }

    private static ProviderAccountTestHost CreateHost() => new(tayOs => tayOs.AddHomeAssistant());

    private static ICredentialAccountProvider Provider(ProviderAccountTestHost host) =>
        Assert.IsAssignableFrom<ICredentialAccountProvider>(host.Services.GetRequiredKeyedService<IAccountProvider>(ProviderId));

    private static Dictionary<string, string> Fields(string server, string token) => new()
    {
        ["server"] = server,
        ["token"] = token
    };

    private static HttpResponseMessage Status() => Json("""{"message":"API running."}""");

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class FakeServer : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Authorization)> Requests { get; } = [];
        public Func<string, HttpResponseMessage> Respond { get; init; } = path =>
            path.EndsWith("/config", StringComparison.Ordinal) ? Json("""{"version":"2026.12.0","location_name":"Private"}""") : Status();

        public HttpClient Client(ServerAccountCredential credential) => new(this)
        {
            BaseAddress = credential.Address,
            DefaultRequestHeaders = { Authorization = AuthenticationHeaderValue.Parse(credential.Authorization!) }
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path, request.Headers.Authorization?.ToString()));
            return Task.FromResult(Respond(path));
        }
    }
}
