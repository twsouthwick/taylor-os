using Microsoft.Extensions.Configuration;
using TayOs.AppHost;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotTokenSourceTests
{
    [Theory]
    [InlineData("set", "env", true, "Parameter")]
    [InlineData(null, "env", true, "Environment")]
    [InlineData(null, null, true, "GitHubCli")]
    [InlineData(null, "", true, "GitHubCli")]
    [InlineData(null, null, false, "None")]
    public void AnExplicitTokenWinsAndOnlyLocalRunsAskGh(string? parameter, string? environment, bool isRunMode, string expected)
    {
        // Arrange
        var configuration = Configuration(new() { ["Parameters:copilot-github-token"] = parameter });

        // Act
        var source = CopilotTokenSource.Select(configuration, environment, isRunMode);

        // Assert
        Assert.Equal(expected, source.ToString());
    }

    [Fact]
    public void TestsCanTurnOffTheGhFallback()
    {
        // Arrange
        var configuration = Configuration(new() { [CopilotTokenSource.UseGitHubCliSetting] = "false" });

        // Act
        var source = CopilotTokenSource.Select(configuration, null, isRunMode: true);

        // Assert
        Assert.Equal(CopilotTokenSourceKind.None, source);
    }

    [Fact]
    public void TheSignedInTokenIsUsedButNeverWritten()
    {
        // Arrange
        var messages = new StringWriter();

        // Act
        var token = CopilotTokenSource.ReadGitHubCliToken(_ => (0, "synthetic-token\n"), messages);

        // Assert
        Assert.Equal("synthetic-token", token);
        Assert.DoesNotContain("synthetic-token", messages.ToString());
    }

    [Theory]
    [InlineData(1, "", "gh auth login")]
    [InlineData(0, "  ", "gh auth login")]
    public void ASignedOutGhLeavesCopilotUnconfiguredWithAnActionableMessage(int exitCode, string output, string hint)
    {
        // Arrange
        var messages = new StringWriter();

        // Act
        var token = CopilotTokenSource.ReadGitHubCliToken(_ => (exitCode, output), messages);

        // Assert
        Assert.Null(token);
        Assert.Contains(hint, messages.ToString());
    }

    [Theory]
    [InlineData(true, "isn't installed")]
    [InlineData(false, "didn't answer in time")]
    public void AMissingOrStalledGhLeavesCopilotUnconfigured(bool missing, string hint)
    {
        // Arrange
        var messages = new StringWriter();

        // Act
        var token = CopilotTokenSource.ReadGitHubCliToken(
            _ => missing ? throw new System.ComponentModel.Win32Exception(2) : null, messages);

        // Assert
        Assert.Null(token);
        Assert.Contains(hint, messages.ToString());
    }

    [Fact]
    public void GhReadsOnlyTheSavedSignInNotAmbientTokenVariables()
    {
        // Arrange
        var environment = new Dictionary<string, string?>
        {
            ["PATH"] = "/synthetic/bin",
            ["GH_TOKEN"] = "ambient",
            ["github_token"] = "ambient",
            ["GH_ENTERPRISE_TOKEN"] = "ambient",
            ["GITHUB_ENTERPRISE_TOKEN"] = "ambient"
        };

        // Act
        CopilotTokenSource.RemoveAmbientTokens(environment);

        // Assert
        Assert.Equal(["PATH"], environment.Keys);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
