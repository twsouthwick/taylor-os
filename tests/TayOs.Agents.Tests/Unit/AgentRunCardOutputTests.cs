using System.Collections.Immutable;
using TayOs.Cards;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AgentRunCardOutputTests
{
    private static readonly BuiltInAgentDefinition CardAgent = new("test.card", "1", "Card agent",
        "A synthetic agent that answers with a card.", "Summarize.", ImmutableArray<BuiltInAgentTool>.Empty) { CardOutput = true };

    [Fact]
    public async Task AnAgentThatOptsInToCardsRequestsACardAndSavesIt()
    {
        // Arrange
        var chat = new ScriptedChatClient("""
            {"type":"AdaptiveCard","version":"1.5","fallbackText":"Unread: 3","body":[
              {"type":"TextBlock","text":"Summary","style":"heading","isSubtle":false},
              {"type":"FactSet","facts":[{"title":"Unread","value":"3"}]}]}
            """);
        var test = new AgentUnitHost { BuiltIns = [AgentUnitHost.Agent, CardAgent] };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        var run = await StartAsync(user, CardAgent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        var (messages, options) = Assert.Single(chat.Runs);
        var format = Assert.IsType<ChatResponseFormatJson>(options!.ResponseFormat);
        Assert.Equal("AdaptiveCard", format.Schema!.Value.GetProperty("properties").GetProperty("type")
            .GetProperty("enum")[0].GetString());
        Assert.Contains("Adaptive Card", Assert.Single(messages).Text, StringComparison.Ordinal);
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal(("Unread: 3", false), (result.Text, result.CardUnavailable));
        Assert.Equal(new Fact("Unread", "3"), Assert.Single(Assert.IsType<FactSet>(result.Card!.Body[1]).Facts));
    }

    [Fact]
    public async Task ACardThatFailsValidationFallsBackToItsText()
    {
        // Arrange
        var chat = new ScriptedChatClient(
            """{"type":"AdaptiveCard","version":"1.5","fallbackText":"Safe text.","body":[{"type":"TextBlock","text":"<b>x</b>"}]}""");
        var test = new AgentUnitHost { BuiltIns = [AgentUnitHost.Agent, CardAgent] };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        var run = await StartAsync(user, CardAgent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal(("Safe text.", null, true), (result.Text, result.Card, result.CardUnavailable));
    }

    [Fact]
    public async Task AnAgentWithoutCardOutputAsksForAndSavesPlainText()
    {
        // Arrange
        var chat = new ScriptedChatClient("Plain result.");
        var test = new AgentUnitHost { BuiltIns = [AgentUnitHost.Agent, CardAgent] };
        await using var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        var run = await StartAsync(user, AgentUnitHost.Agent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        Assert.Null(Assert.Single(chat.Runs).Options!.ResponseFormat);
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal(("Plain result.", null, false), (result.Text, result.Card, result.CardUnavailable));
    }

    private static async Task<Guid> StartAsync(TayOsTestHost.OpenedUser user, BuiltInAgentDefinition agent)
    {
        var start = await user.Agents.BuiltIn.StartAsync(agent.Id, agent.Version, new Dictionary<string, string>(), true, default);
        return start.RunId ?? throw new InvalidOperationException(start.Error);
    }
}
