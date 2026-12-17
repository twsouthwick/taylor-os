using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotToolPolicyTests
{
    [Fact]
    public void NoToolsAreExposedToCopilotSessions() => Assert.Empty(CopilotToolPolicy.AllowedTools);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("shell")]
    [InlineData("bash")]
    [InlineData("view")]
    [InlineData("github-mcp-server-get_file_contents")]
    public void EveryToolRequestIsDenied(string? toolName) => Assert.False(CopilotToolPolicy.IsAllowed(toolName));
}
