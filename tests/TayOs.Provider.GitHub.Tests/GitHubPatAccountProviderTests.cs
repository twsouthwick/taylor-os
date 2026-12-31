using System.Net;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.GitHub.Tests;

[Trait("Category", "Unit")]
public sealed class GitHubPatAccountProviderTests
{
    private const string PatProviderId = "github-pat";
    private const string ClassicToken = "ghp_0123456789abcdefghijABCDEFGHIJ012345";
    private const string LegacyToken = "0123456789abcdef0123456789ABCDEF01234567";
    private const string UserJson = """{"id":583231,"login":"octocat","name":"The Octocat"}""";
    private static readonly ConnectedAccountAccess Activity = new("github.activity");
    private static readonly ConnectedAccountAccess PrivateRepositories = new("github.private-repos", "tasks.read");

    [Theory]
    [InlineData(ClassicToken)]
    [InlineData(LegacyToken)]
    [InlineData("  " + ClassicToken + " ")]
    public void ClassicTokensAreSentOnlyToTheGitHubApi(string token)
    {
        // Arrange
        var provider = Provider();

        // Act
        var credential = provider.Validate(Token(token));

        // Assert
        Assert.NotNull(credential);
        Assert.Equal(new Uri("https://api.github.com/"), credential.Address);
        Assert.Equal($"Bearer {token.Trim()}", credential.Authorization);
    }

    [Theory]
    [InlineData("github_pat_11ABCDEFG0123456789_abcdefghijklmnopqrstuvwxyz")]
    [InlineData("gho_0123456789abcdefghijABCDEFGHIJ012345")]
    [InlineData("ghp_short")]
    [InlineData("ghp_0123456789abcdefghijABCDEFGHIJ01234-")]
    [InlineData("0123456789abcdef0123456789abcdef0123456g")]
    [InlineData("not a token")]
    public void OtherTokenShapesAreRefusedWithoutBeingSent(string token)
    {
        // Arrange
        var provider = Provider();

        // Act
        var credential = provider.Validate(Token(token));

        // Assert
        Assert.Null(credential);
    }

    [Theory]
    [InlineData("github_pat_11ABCDEFG0123456789_abcdefghijklmnopqrstuvwxyz", true)]
    [InlineData(ClassicToken, false)]
    [InlineData(LegacyToken, false)]
    public void FineGrainedTokensAreRefusedBecauseTheyCantReadNotifications(string token, bool refused)
    {
        // Arrange
        var provider = Provider();

        // Act
        var reason = provider.RefuseInput(Token(token));

        // Assert
        if (refused)
        {
            Assert.Contains("fine-grained", reason, StringComparison.Ordinal);
            Assert.Contains("notifications", reason, StringComparison.Ordinal);
            Assert.DoesNotContain(token, reason, StringComparison.Ordinal);
        }
        else
        {
            Assert.Null(reason);
        }
    }

    [Theory]
    [InlineData("read:user, notifications", "github.activity,notifications.read")]
    [InlineData("user, notifications", "github.activity,notifications.read")]
    [InlineData("read:user, repo", "github.activity,notifications.read,github.private-repos")]
    [InlineData("repo", "notifications.read")]
    [InlineData("user", "tasks.read")]
    public async Task TokenScopesCoverTheSelectedAreas(string scopes, string selected)
    {
        // Arrange
        using var api = new ScriptedHttpHandler(User(scopes));
        using var client = Client(api);
        var access = new ConnectedAccountAccess(selected.Split(','));

        // Act
        var verification = await Provider().CheckAsync(client, access, default);

        // Assert
        var accepted = Assert.IsType<CredentialVerification.Accepted>(verification);
        Assert.Equal("583231", accepted.Profile.Id);
        Assert.Equal("The Octocat", accepted.Profile.DisplayName);
        var request = Assert.Single(api.Requests);
        Assert.Equal(new Uri("https://api.github.com/user"), request.RequestUri);
        Assert.Null(request.Headers.Authorization);
    }

    [Theory]
    [InlineData("read:user", "github.activity,notifications.read", "This token is missing the notifications scope.")]
    [InlineData("notifications", "github.activity", "This token is missing the read:user scope.")]
    [InlineData("read:user, notifications", "github.private-repos", "This token is missing the repo scope.")]
    [InlineData("", "github.activity,notifications.read", "This token is missing the read:user and notifications scopes.")]
    [InlineData("notifications", "github.activity,tasks.read", "This token is missing the read:user scope.")]
    public async Task ASelectedAreaTheTokenLacksRefusesTheSaveNamingTheMissingScopes(string scopes, string selected, string reason)
    {
        // Arrange
        using var api = new ScriptedHttpHandler(User(scopes));
        using var client = Client(api);
        var access = new ConnectedAccountAccess(selected.Split(','));

        // Act
        var verification = await Provider().CheckAsync(client, access, default);

        // Assert
        var refused = Assert.IsType<CredentialVerification.Refused>(verification);
        Assert.StartsWith(reason, refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenThatReportsNoScopesIsRefusedAsFineGrained()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(UserJson) });
        using var client = Client(api);

        // Act
        var verification = await Provider().CheckAsync(client, Activity, default);

        // Assert
        var refused = Assert.IsType<CredentialVerification.Refused>(verification);
        Assert.Contains("notifications", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARejectedTokenIsRefusedWithSafeText()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"message":"Bad credentials"}"""),
        });
        using var client = Client(api);

        // Act
        var verification = await Provider().CheckAsync(client, Activity, default);

        // Assert
        var refused = Assert.IsType<CredentialVerification.Refused>(verification);
        Assert.Contains("rejected", refused.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2026-03-14 15:00:00 UTC", "2026-03-14T15:00:00+00:00")]
    [InlineData("2026-03-14 15:00:00 -0700", "2026-03-14T22:00:00+00:00")]
    [InlineData("2026-03-14 15:00:00 +05:30", "2026-03-14T09:30:00+00:00")]
    [InlineData(null, null)]
    public async Task TheTokensReportedExpiryDrivesTheKeyCountdown(string? header, string? expected)
    {
        // Arrange
        var response = User("read:user");
        if (header is not null)
        {
            response.Headers.TryAddWithoutValidation("github-authentication-token-expiration", header);
        }
        using var api = new ScriptedHttpHandler(response);
        using var client = Client(api);

        // Act
        var verification = await Provider().CheckAsync(client, Activity, default);

        // Assert
        var accepted = Assert.IsType<CredentialVerification.Accepted>(verification);
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture),
            accepted.ExpiresAtUtc);
    }

    [Theory]
    [InlineData("next Tuesday")]
    [InlineData("2026-03-14")]
    [InlineData("2026-13-14 15:00:00 UTC")]
    public async Task AMalformedExpiryRefusesTheToken(string header)
    {
        // Arrange
        var response = User("read:user");
        response.Headers.TryAddWithoutValidation("github-authentication-token-expiration", header);
        using var api = new ScriptedHttpHandler(response);
        using var client = Client(api);

        // Act
        var verification = await Provider().CheckAsync(client, Activity, default);

        // Assert
        var refused = Assert.IsType<CredentialVerification.Refused>(verification);
        Assert.Contains("expiry", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenAccountBindsTheSameGitHubApiThroughTheHostsAuthenticatedClient()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
        using var client = Client(api);
        await using var host = new ProviderAccountTestHost(tayOs => tayOs.AddGitHub());
        var account = await host.BindCredentialAsync(PatProviderId, new("583231", "The Octocat"),
            new(new Uri("https://api.github.com/"), $"Bearer {ClassicToken}"), client, PrivateRepositories);

        // Act
        using var json = await GitHubTestServices.GetAsync(account.Features, "notifications?per_page=1");

        // Assert
        var request = Assert.Single(api.Requests);
        Assert.Equal(new Uri("https://api.github.com/notifications?per_page=1"), request.RequestUri);
        Assert.Null(request.Headers.Authorization);
        Assert.Equal(["2022-11-28"], request.Headers.GetValues("X-GitHub-Api-Version"));
        Assert.NotNull(account.Features.Get<TayOs.Tasks.ITaskReadFeature>());
    }

    [Fact]
    public async Task AnotherCredentialProvidersAccountGetsNoGitHubFeatures()
    {
        // Arrange
        using var api = new ScriptedHttpHandler();
        using var client = Client(api);
        await using var host = new ProviderAccountTestHost(tayOs => tayOs.AddGitHub());

        // Act
        var account = await host.BindCredentialAsync(PatProviderId, new("583231", "The Octocat"),
            new(new Uri("https://api.github.com/"), $"Bearer {ClassicToken}"), client, Activity, matchingProvider: false);

        // Assert
        Assert.DoesNotContain(account.Features, feature => feature.Key.Name == "GitHubApi");
    }

    private static ICredentialAccountProvider Provider()
    {
        using var host = GitHubTestServices.CreateBuilder().Build();
        return Assert.IsAssignableFrom<ICredentialAccountProvider>(
            host.Services.GetRequiredKeyedService<IAccountProvider>(PatProviderId));
    }

    private static Dictionary<string, string> Token(string token) => new() { ["token"] = token };

    private static HttpClient Client(HttpMessageHandler handler) => new(handler) { BaseAddress = new Uri("https://api.github.com/") };

    private static HttpResponseMessage User(string scopes)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(UserJson) };
        response.Headers.TryAddWithoutValidation("X-OAuth-Scopes", scopes);
        return response;
    }
}
