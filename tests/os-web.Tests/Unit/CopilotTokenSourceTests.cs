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
        var configuration = Configuration(new() { ["Parameters:copilot-github-token"] = parameter });

        Assert.Equal(expected, CopilotTokenSource.Select(configuration, environment, isRunMode).ToString());
    }

    [Fact]
    public void TestsCanTurnOffTheGhFallback()
    {
        var configuration = Configuration(new() { [CopilotTokenSource.UseGitHubCliSetting] = "false" });

        Assert.Equal(CopilotTokenSourceKind.None, CopilotTokenSource.Select(configuration, null, isRunMode: true));
    }

    [Fact]
    public void TheSignedInTokenIsUsedButNeverWritten()
    {
        var messages = new StringWriter();

        var token = CopilotTokenSource.ReadGitHubCliToken(_ => (0, "synthetic-token\n"), messages);

        Assert.Equal("synthetic-token", token);
        Assert.DoesNotContain("synthetic-token", messages.ToString());
    }

    [Theory]
    [InlineData(1, "", "gh auth login")]
    [InlineData(0, "  ", "gh auth login")]
    public void ASignedOutGhLeavesCopilotUnconfiguredWithAnActionableMessage(int exitCode, string output, string hint)
    {
        var messages = new StringWriter();

        Assert.Null(CopilotTokenSource.ReadGitHubCliToken(_ => (exitCode, output), messages));
        Assert.Contains(hint, messages.ToString());
    }

    [Fact]
    public void AMissingOrStalledGhLeavesCopilotUnconfigured()
    {
        var missing = new StringWriter();
        var stalled = new StringWriter();

        Assert.Null(CopilotTokenSource.ReadGitHubCliToken(_ => throw new System.ComponentModel.Win32Exception(2), missing));
        Assert.Null(CopilotTokenSource.ReadGitHubCliToken(_ => null, stalled));
        Assert.Contains("isn't installed", missing.ToString());
        Assert.Contains("didn't answer in time", stalled.ToString());
    }

    [Fact]
    public void GhReadsOnlyTheSavedSignInNotAmbientTokenVariables()
    {
        var environment = new Dictionary<string, string?>
        {
            ["PATH"] = "/synthetic/bin",
            ["GH_TOKEN"] = "ambient",
            ["github_token"] = "ambient",
            ["GH_ENTERPRISE_TOKEN"] = "ambient",
            ["GITHUB_ENTERPRISE_TOKEN"] = "ambient"
        };

        CopilotTokenSource.RemoveAmbientTokens(environment);

        Assert.Equal(["PATH"], environment.Keys);
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
