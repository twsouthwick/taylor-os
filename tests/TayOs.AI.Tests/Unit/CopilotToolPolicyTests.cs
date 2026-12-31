using TayOs.Services;
using TayOs.Ai;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotToolPolicyTests
{
    [Fact]
    public void NoToolsAreExposedToCopilotSessions()
    {
        // Arrange

        // Act
        var tools = CopilotToolPolicy.AllowedTools;

        // Assert
        Assert.Empty(tools);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("shell")]
    [InlineData("bash")]
    [InlineData("view")]
    [InlineData("github-mcp-server-get_file_contents")]
    public void EveryToolRequestIsDenied(string? toolName)
    {
        // Arrange

        // Act
        var allowed = CopilotToolPolicy.IsAllowed(toolName);

        // Assert
        Assert.False(allowed);
    }

    [Theory]
    [InlineData("list_group", true)]
    [InlineData("shell", false)]
    public void OnlyTheRequestsOwnCustomToolsArePermitted(string toolName, bool expected)
    {
        // Arrange
        var request = Request(exposeTool: true);

        // Act
        var allowed = CopilotToolPolicy.IsAllowed(toolName, request);

        // Assert
        Assert.Equal(expected, allowed);
    }

    [Theory]
    [InlineData("list_group", true, true)]
    [InlineData("shell", true, false)]
    [InlineData("list_group", false, false)]
    public void PermissionRequestsApproveOnlyToolsExposedByTheAgentRequest(string toolName, bool exposeTool, bool expected)
    {
        // Arrange
        var request = Request(exposeTool);
        var permission = new Microsoft.Copilot.PermissionRequestCustomTool { ToolName = toolName, ToolDescription = "Synthetic." };

        // Act
        var approved = CopilotToolPolicy.Approves(permission, request);

        // Assert
        Assert.Equal(expected, approved);
    }

    private static AgentRequest Request(bool exposeTool) => new("synthetic", "Synthetic.")
    {
        Tools = exposeTool ? [Microsoft.Extensions.AI.AIFunctionFactory.Create(() => "ok", "list_group")] : []
    };
}
