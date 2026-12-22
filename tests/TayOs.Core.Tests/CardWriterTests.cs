using TayOs.Cards;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class CardWriterTests
{
    [Fact]
    public void WrittenCardParsesBackToTheSameCard()
    {
        var card = Card.Create()
            .Text("Archive newsletters", heading: true)
            .Text("Five \"weekly\" digests", subtle: true)
            .Facts(new Fact("Sender", "news@example.com"))
            .Container(Card.Create().Text("Older than 30 days"), ContainerStyle.Warning)
            .ActionSet(
                CardAction.Submit("Archive", "mail.archive", new Dictionary<string, string> { ["id"] = "m1", ["alias"] = "personal" })
                    with { Style = CardActionStyle.Destructive },
                CardAction.OpenUrl("Open", new Uri("https://example.com/inbox")) with { Enabled = false })
            .Build("Archive five newsletters");

        var json = CardWriter.Write(card);
        var parsed = Assert.IsType<CardParseResult.Success>(CardParser.Parse(json)).Card;

        Assert.Equal(json, CardWriter.Write(parsed));
        Assert.Equal("Archive five newsletters", parsed.FallbackText);
        var actions = Assert.IsType<ActionSet>(parsed.Body[^1]).Actions;
        var submit = Assert.IsType<SubmitAction>(actions[0]);
        Assert.Equal(("mail.archive", CardActionStyle.Destructive, "m1"), (submit.Verb, submit.Style, submit.Data["id"]));
        Assert.False(Assert.IsType<OpenUrlAction>(actions[1]).Enabled);
    }

    [Fact]
    public void RefusesACardThatOnlyHasFallbackText()
    {
        var fallback = Assert.IsType<CardParseResult.Success>(CardParser.Parse(
            """{"type":"AdaptiveCard","version":"2.0","fallbackText":"Update","body":[]}""")).Card;

        Assert.Throws<ArgumentException>(() => CardWriter.Write(fallback));
    }

    [Fact]
    public void RefusesACardTheParserWouldRejectAsTooLarge()
    {
        // The card wrapper and one TextBlock add well under 100 bytes to the text.
        var fits = Card.Create().Text(new string('x', CardParser.MaxJsonBytes - 100)).Build();
        var tooLarge = Card.Create().Text(new string('x', CardParser.MaxJsonBytes)).Build();

        Assert.IsType<CardParseResult.Success>(CardParser.Parse(CardWriter.Write(fits)));
        Assert.Throws<ArgumentException>(() => CardWriter.Write(tooLarge));
    }
}
