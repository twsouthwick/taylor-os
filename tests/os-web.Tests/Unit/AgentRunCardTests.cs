using System.Text.Json;
using TayOs.Cards;
using TayOs.Services.AgentRuns;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class AgentRunCardTests
{
    private const string Valid = """
        {"type":"AdaptiveCard","version":"1.5","fallbackText":"Unread: 3","body":[
          {"type":"TextBlock","text":"**Summary**","style":"heading","isSubtle":false},
          {"type":"Container","style":"good","items":[{"type":"FactSet","facts":[{"title":"Unread","value":"3"}]}]}]}
        """;

    [Fact]
    public void ValidCardsKeepTheirJsonAndFallbackText()
    {
        var (text, card) = AgentRunCards.Read("```json\n" + Valid + "\n```", 8_000);

        Assert.Equal("Unread: 3", text);
        Assert.IsType<CardParseResult.Success>(CardParser.Parse(card.Json!));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\\u0007")]
    public void CardsWithoutFallbackTextUseTheirFlattenedText(string fallbackText)
    {
        var (text, card) = AgentRunCards.Read(Valid.Replace("Unread: 3", fallbackText), 8_000);

        Assert.Equal("**Summary** Unread: 3", text);
        Assert.NotNull(card.Json);
    }

    [Theory]
    [InlineData("Plain text only.", "Plain text only.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Safe text.","body":[{"type":"TextBlock","text":"<b>x</b>"}]}""", "Safe text.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Only images.","body":[{"type":"Image","url":"https://example.test/x.png"}]}""", "Only images.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Empty.","body":[]}""", "Empty.")]
    [InlineData("""{"type":"AdaptiveCard","version":"2.0","fallbackText":"Newer.","body":[]}""", "Newer.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Blank.","body":[{"type":"FactSet","facts":[]},{"type":"Container","items":[{"type":"TextBlock","text":" "}]}]}""", "Blank.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Nested.","body":[{"type":"Container","items":[{"type":"Container","items":[{"type":"TextBlock","text":"Deep"}]}]}]}""", "Nested.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"No actions.","body":[{"type":"TextBlock","text":"Hi"},{"type":"ActionSet","actions":[{"type":"Action.OpenUrl","title":"Open","url":"https://example.test/"}]}]}""", "No actions.")]
    public void MalformedOrDisallowedRepliesFallBackToTheirText(string reply, string expected)
    {
        var (text, card) = AgentRunCards.Read(reply, 8_000);

        Assert.Equal(expected, text);
        Assert.Null(card.Json);
    }

    [Fact]
    public void OversizedCardsFallBackToTheirText()
    {
        var facts = string.Join(",", Enumerable.Repeat("""{"title":"Item","value":"Value"}""", CardParser.MaxJsonBytes / 30));
        var reply = $$"""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Too large.","body":[{"type":"FactSet","facts":[{{facts}}]}]}""";
        Assert.InRange(reply.Length, CardParser.MaxJsonBytes + 1, AgentRunCards.MaxReplyLength);

        var (text, card) = AgentRunCards.Read(reply, 8_000);

        Assert.Equal("Too large.", text);
        Assert.Null(card.Json);
    }

    [Fact]
    public void RepliesPastTheParsingLimitKeepABoundedExcerpt()
    {
        var (text, card) = AgentRunCards.Read(new string('x', AgentRunCards.MaxReplyLength + 1), 8_000);

        Assert.Equal(new string('x', 8_000), text);
        Assert.Null(card.Json);
    }

    [Fact]
    public void SchemaRequiresTheSupportedCardShape()
    {
        var schema = AgentRunCards.Schema;
        Assert.Equal(["type", "version", "fallbackText", "body"],
            schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        var elements = schema.GetProperty("properties").GetProperty("body").GetProperty("items").GetProperty("anyOf")
            .EnumerateArray().Select(item => item.GetProperty("properties").GetProperty("type").GetProperty("enum")[0].GetString());
        Assert.Equal(["TextBlock", "FactSet", "Container"], elements);
        Assert.Equal(JsonValueKind.False, schema.GetProperty("additionalProperties").ValueKind);
    }
}
