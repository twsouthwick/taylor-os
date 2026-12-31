using System.Net;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Provider.GitHub.Tests;

[Trait("Category", "Unit")]
public sealed class GitHubApiTests
{
    [Fact]
    public async Task ReadsSendTheAccountTokenAndGitHubHeadersToTheApiRoot()
    {
        // Arrange
        using var api = new ScriptedHttpHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") });
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var features = GitHubTestServices.Bind(host.Services, accessToken: "synthetic-token");

        // Act
        using var json = await GitHubTestServices.GetAsync(features, "notifications?per_page=1");

        // Assert
        var request = Assert.Single(api.Requests);
        Assert.Equal(new Uri("https://api.github.com/notifications?per_page=1"), request.RequestUri);
        Assert.Equal("Bearer synthetic-token", request.Headers.Authorization?.ToString());
        Assert.Equal("application/vnd.github+json", request.Headers.Accept.ToString());
        Assert.Equal(["2022-11-28"], request.Headers.GetValues("X-GitHub-Api-Version"));
        Assert.NotEmpty(request.Headers.UserAgent);
        Assert.Equal(System.Text.Json.JsonValueKind.Array, json.RootElement.ValueKind);
    }

    [Theory]
    [InlineData("https://example.test/steal")]
    [InlineData("//example.test/steal")]
    [InlineData("/notifications")]
    public async Task PathsOutsideTheApiRootAreRefusedWithoutSendingTheToken(string path)
    {
        // Arrange
        using var api = new ScriptedHttpHandler();
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var features = GitHubTestServices.Bind(host.Services);

        // Act
        var error = await Record.ExceptionAsync(() => GitHubTestServices.GetAsync(features, path));

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, null, null, "", AccountProviderFailure.ReconnectRequired)]
    [InlineData(HttpStatusCode.TooManyRequests, null, null, "", AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.Forbidden, "x-ratelimit-remaining", "0", "", AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.Forbidden, "retry-after", "60", "", AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.Forbidden, null, null, """{"message":"You have exceeded a secondary rate limit."}""",
        AccountProviderFailure.Throttled)]
    [InlineData(HttpStatusCode.Forbidden, "x-ratelimit-remaining", "4999", """{"message":"Resource protected by organization SAML enforcement."}""",
        AccountProviderFailure.NotFound)]
    [InlineData(HttpStatusCode.NotFound, null, null, "", AccountProviderFailure.NotFound)]
    [InlineData(HttpStatusCode.BadGateway, null, null, "", AccountProviderFailure.Transient)]
    public async Task FailedReadsMapToTheFailureTheJobReports(HttpStatusCode status, string? header, string? value, string body,
        AccountProviderFailure expected)
    {
        // Arrange
        var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
        if (header is not null)
            response.Headers.TryAddWithoutValidation(header, value);
        using var api = new ScriptedHttpHandler(response);
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var features = GitHubTestServices.Bind(host.Services);

        // Act
        var error = await Record.ExceptionAsync(() => GitHubTestServices.GetAsync(features, "notifications"));

        // Assert
        Assert.Equal(expected, Assert.IsType<AccountProviderException>(error).Failure);
    }

    [Fact]
    public async Task AGrantFromAReplacedClientAsksToReconnectWithoutARequest()
    {
        // Arrange
        using var api = new ScriptedHttpHandler();
        using var host = GitHubTestServices.CreateBuilder(api: api).Build();
        var features = GitHubTestServices.Bind(host.Services, isCurrentClient: false);

        // Act
        var error = await Record.ExceptionAsync(() => GitHubTestServices.GetAsync(features, "notifications"));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, Assert.IsType<AccountProviderException>(error).Failure);
        Assert.Empty(api.Requests);
    }
}
