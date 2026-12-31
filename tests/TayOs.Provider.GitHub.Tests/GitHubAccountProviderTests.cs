using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TayOs.Plugins;
using TayOs.Tasks;
using Xunit;

namespace TayOs.Provider.GitHub.Tests;

[Trait("Category", "Unit")]
public sealed class GitHubAccountProviderTests
{
    [Fact]
    public void GitHubSuppliesAnExpiringTokenOAuthAppRegistrationToTheHost()
    {
        // Arrange
        var builder = GitHubTestServices.CreateBuilder();
        using var host = builder.Build();

        // Act
        var configuration = GitHubTestServices.ReadConfiguration(builder, host.Services);

        // Assert
        var registration = Assert.IsType<AccountProviderRegistration>(configuration.Registration);
        Assert.Equal("https://github.com/login/oauth/authorize", registration.AuthorizationEndpoint);
        Assert.Equal("https://github.com/login/oauth/access_token", registration.TokenEndpoint);
        Assert.Equal(["offline_access"], registration.SignInScopes);
        Assert.Equal(',', registration.GrantedScopeDelimiter);
        var profile = Assert.IsType<OAuthAccountProfile>(registration.Profile);
        Assert.Equal(new Uri("https://api.github.com/user"), profile.Endpoint);
        Assert.Equal("application/vnd.github+json", profile.Headers["Accept"]);
        Assert.Equal("2022-11-28", profile.Headers["X-GitHub-Api-Version"]);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("Ov23liSynthetic00000", null, "GITHUB_CLIENT_SECRET")]
    [InlineData("Iv23liGitHubAppClient", "synthetic-secret", "GITHUB_CLIENT_ID")]
    [InlineData("has space", "synthetic-secret", "GITHUB_CLIENT_ID")]
    public void MissingOrInvalidSettingsLeaveGitHubUnconfigured(string? clientId, string? secret, string? invalid)
    {
        // Arrange
        var builder = GitHubTestServices.CreateBuilder(clientId, secret);
        using var host = builder.Build();

        // Act
        var configuration = GitHubTestServices.ReadConfiguration(builder, host.Services);

        // Assert
        Assert.Null(configuration.Registration);
        Assert.Equal(invalid is null ? [] : [invalid], configuration.InvalidSettings);
    }

    [Theory]
    [InlineData("""{"id":583231,"login":"octocat","name":"The Octocat"}""", "583231", "The Octocat")]
    [InlineData("""{"id":583231,"login":"octocat","name":null}""", "583231", "octocat")]
    [InlineData("""{"id":583231,"login":"octocat","name":"  "}""", "583231", "octocat")]
    [InlineData("""{"id":"583231","login":"octocat"}""", null, null)]
    [InlineData("""{"id":0,"login":"octocat"}""", null, null)]
    [InlineData("""{"login":"octocat"}""", null, null)]
    [InlineData("""[]""", null, null)]
    public void TheProfileUsesTheDurableNumericIdAndShowsTheNameOrLogin(string json, string? id, string? displayName)
    {
        // Arrange
        var builder = GitHubTestServices.CreateBuilder();
        using var host = builder.Build();
        var profile = GitHubTestServices.ReadConfiguration(builder, host.Services).Registration!.Profile!;
        using var token = JsonDocument.Parse("""{"access_token":"synthetic"}""");
        using var user = JsonDocument.Parse(json);

        // Act
        var account = profile.Read(token.RootElement, user.RootElement);

        // Assert
        Assert.Equal(id, account?.Id);
        Assert.Equal(displayName, account?.DisplayName);
    }

    [Fact]
    public void EachAreaRequestsItsOwnScopeAndOnlyPrivateRepositoriesIsOptInWithWriteAccess()
    {
        // Arrange
        using var host = GitHubTestServices.CreateBuilder().Build();

        // Act
        var options = host.Services.GetRequiredService<IOptions<ConnectedAccountScopeOptions>>().Value;

        // Assert
        var requests = options.Requests.Where(request => request.Provider == GitHubTestServices.ProviderId)
            .ToDictionary(request => request.Access);
        Assert.Equal(["read:user"], requests["github.activity"].Scopes);
        Assert.Equal(["notifications"], requests[NotificationsAccountAccess.ReadId].Scopes);
        Assert.Equal(["read:user"], requests[TasksAccountAccess.ReadId].Scopes);
        Assert.Equal(["repo"], requests["github.private-repos"].Scopes);
        Assert.Equal(4, requests.Count);
        Assert.Equal([false, false, false, true], new[]
            { "github.activity", NotificationsAccountAccess.ReadId, TasksAccountAccess.ReadId, "github.private-repos" }
            .Select(id => requests[id].IncludesWriteAccess));
        Assert.Equal(typeof(ITaskReadFeature), Assert.Single(requests[TasksAccountAccess.ReadId].Features));
        Assert.True(options.Area("github.activity")!.SelectedByDefault);
        Assert.True(options.Area(NotificationsAccountAccess.ReadId)!.SelectedByDefault);
        Assert.False(options.Area("github.private-repos")!.SelectedByDefault);
        Assert.Contains("read and write", options.Area("github.private-repos")!.Help, StringComparison.Ordinal);
    }

    [Fact]
    public void AnotherProvidersAccountGetsNoGitHubFeatures()
    {
        // Arrange
        using var api = new TayOs.Testing.Fakes.ScriptedHttpHandler();
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();

        // Act
        var features = GitHubTestServices.Bind(host.Services, gitHubRow: false);

        // Assert
        Assert.Empty(features);
    }
}
