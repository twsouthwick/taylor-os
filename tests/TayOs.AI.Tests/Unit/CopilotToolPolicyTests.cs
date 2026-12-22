using TayOs.Services;
using TayOs.Ai;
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

    [Fact]
    public void OnlyTheRequestsOwnCustomToolsArePermitted()
    {
        var request = new AgentRequest("synthetic", "Synthetic.") { Tools = [Microsoft.Extensions.AI.AIFunctionFactory.Create(() => "ok", "list_group")] };

        Assert.True(CopilotToolPolicy.IsAllowed("list_group", request));
        Assert.False(CopilotToolPolicy.IsAllowed("shell", request));
        Assert.True(CopilotToolPolicy.Approves(new Microsoft.Copilot.PermissionRequestCustomTool { ToolName = "list_group", ToolDescription = "Synthetic." }, request));
        Assert.False(CopilotToolPolicy.Approves(new Microsoft.Copilot.PermissionRequestCustomTool { ToolName = "shell", ToolDescription = "Synthetic." }, request));
        Assert.False(CopilotToolPolicy.Approves(new Microsoft.Copilot.PermissionRequestCustomTool { ToolName = "list_group", ToolDescription = "Synthetic." },
            new AgentRequest("synthetic", "Synthetic.")));
    }
}
