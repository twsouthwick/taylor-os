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

    [Fact]
    public void CardsWithoutFallbackTextUseTheirFlattenedText()
    {
        var (text, card) = AgentRunCards.Read(Valid.Replace("Unread: 3", " "), 8_000);

        Assert.Equal("**Summary** Unread: 3", text);
        Assert.NotNull(card.Json);
    }

    [Theory]
    [InlineData("Plain text only.", "Plain text only.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Safe text.","body":[{"type":"TextBlock","text":"<b>x</b>"}]}""", "Safe text.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Only images.","body":[{"type":"Image","url":"https://example.test/x.png"}]}""", "Only images.")]
    [InlineData("""{"type":"AdaptiveCard","version":"1.5","fallbackText":"Empty.","body":[]}""", "Empty.")]
    [InlineData("""{"type":"AdaptiveCard","version":"2.0","fallbackText":"Newer.","body":[]}""", "Newer.")]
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
