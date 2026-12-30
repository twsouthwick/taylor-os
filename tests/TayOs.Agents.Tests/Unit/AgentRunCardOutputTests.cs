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

    [Fact]
    public async Task AValidCardInAFencedReplyIsSavedWithItsFallbackText()
    {
        // Arrange
        var chat = new ScriptedChatClient("```json\n" + Valid + "\n```");
        var (host, user, jobs) = await OpenAsync(chat);
        await using var _ = host;
        var run = await StartAsync(user, CardAgent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal(("Unread: 3", false), (result.Text, result.CardUnavailable));
        Assert.Equal(ContainerStyle.Good, Assert.IsType<Container>(result.Card!.Body[1]).Style);
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\\u0007")]
    public async Task ACardWithoutUsableFallbackTextIsSavedWithItsFlattenedText(string fallbackText)
    {
        // Arrange
        var chat = new ScriptedChatClient(Valid.Replace("Unread: 3", fallbackText, StringComparison.Ordinal));
        var (host, user, jobs) = await OpenAsync(chat);
        await using var _ = host;
        var run = await StartAsync(user, CardAgent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal("**Summary** Unread: 3", result.Text);
        Assert.NotNull(result.Card);
    }

    [Theory]
    [InlineData("Plain text only.", "Plain text only.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Only images.","body":[{"type":"Image","url":"https://example.test/x.png"}]}""", "Only images.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Empty.","body":[]}""", "Empty.")]
    [InlineData("""{"type":"AdaptiveCard","version":"2.0","fallbackText":"Newer.","body":[]}""", "Newer.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Blank.","body":[{"type":"FactSet","facts":[]},{"type":"Container","items":[{"type":"TextBlock","text":" "}]}]}""", "Blank.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Nested.","body":[{"type":"Container","items":[{"type":"Container","items":[{"type":"TextBlock","text":"Deep"}]}]}]}""", "Nested.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"No actions.","body":[{"type":"TextBlock","text":"Hi"},{"type":"ActionSet","actions":[{"type":"Action.OpenUrl","title":"Open","url":"https://example.test/"}]}]}""", "No actions.")]
    public async Task AMalformedOrDisallowedCardReplyIsSavedAsItsTextOnly(string reply, string expected)
    {
        // Arrange
        var (host, user, jobs) = await OpenAsync(new ScriptedChatClient(reply));
        await using var _ = host;
        var run = await StartAsync(user, CardAgent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal((expected, null), (result.Text, result.Card));
    }

    [Fact]
    public async Task AnOversizedCardIsSavedAsItsFallbackTextOnly()
    {
        // Arrange
        var facts = string.Join(",", Enumerable.Repeat("""{"title":"Item","value":"Value"}""", CardParser.MaxJsonBytes / 30));
        var reply = $$"""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Too large.","body":[{"type":"FactSet","facts":[{{facts}}]}]}""";
        var (host, user, jobs) = await OpenAsync(new ScriptedChatClient(reply));
        await using var _ = host;
        var run = await StartAsync(user, CardAgent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        Assert.InRange(reply.Length, CardParser.MaxJsonBytes + 1, 4 * CardParser.MaxJsonBytes);
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal(("Too large.", null), (result.Text, result.Card));
    }

    [Fact]
    public async Task ACardReplyPastTheParsingLimitIsSavedAsABoundedExcerpt()
    {
        // Arrange
        var (host, user, jobs) = await OpenAsync(new ScriptedChatClient(new string('x', 4 * CardParser.MaxJsonBytes + 1)));
        await using var _ = host;
        var run = await StartAsync(user, CardAgent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        var result = (await user.Agents.History.ReadAsync(run, default))!.Result!;
        Assert.Equal((new string('x', 8_000), null), (result.Text, result.Card));
    }

    [Fact]
    public async Task TheCardSchemaSentToTheModelAllowsOnlyTheSupportedCardShape()
    {
        // Arrange
        var chat = new ScriptedChatClient(Valid);
        var (host, user, jobs) = await OpenAsync(chat);
        await using var _ = host;
        var run = await StartAsync(user, CardAgent);

        // Act
        await jobs.RunAsync(run);

        // Assert
        var schema = Assert.IsType<ChatResponseFormatJson>(Assert.Single(chat.Runs).Options!.ResponseFormat).Schema!.Value;
        Assert.Equal(["type", "version", "fallbackText", "body"],
            schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        var elements = schema.GetProperty("properties").GetProperty("body").GetProperty("items").GetProperty("anyOf")
            .EnumerateArray().Select(item => item.GetProperty("properties").GetProperty("type").GetProperty("enum")[0].GetString());
        Assert.Equal(["TextBlock", "FactSet", "Container"], elements);
        Assert.Equal(System.Text.Json.JsonValueKind.False, schema.GetProperty("additionalProperties").ValueKind);
    }

    private const string Valid = """
        {"type":"AdaptiveCard","version":"1.5","fallbackText":"Unread: 3","body":[
          {"type":"TextBlock","text":"**Summary**","style":"heading","isSubtle":false},
          {"type":"Container","style":"good","items":[{"type":"FactSet","facts":[{"title":"Unread","value":"3"}]}]}]}
        """;

    private static async Task<(TayOsTestHost Host, TayOsTestHost.OpenedUser User, AgentJobs Jobs)> OpenAsync(IChatClient chat)
    {
        var test = new AgentUnitHost { BuiltIns = [AgentUnitHost.Agent, CardAgent] };
        var host = test.Build();
        var (user, jobs) = await test.OpenAsync(host, chat);
        return (host, user, jobs);
    }

    private static async Task<Guid> StartAsync(TayOsTestHost.OpenedUser user, BuiltInAgentDefinition agent)
    {
        var start = await user.Agents.BuiltIn.StartAsync(agent.Id, agent.Version, new Dictionary<string, string>(), true, default);
        return start.RunId ?? throw new InvalidOperationException(start.Error);
    }
}
