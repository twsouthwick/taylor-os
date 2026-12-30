using TayOs.Cards;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class CardWriterTests
{
    [Fact]
    public void WrittenCardParsesBackToTheSameCard()
    {
        // Arrange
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

        // Act
        var json = CardWriter.Write(card);

        // Assert
        var parsed = Assert.IsType<CardParseResult.Success>(CardParser.Parse(json)).Card;

        Assert.Equal(json, CardWriter.Write(parsed));
        Assert.Equal("Archive five newsletters", parsed.FallbackText);
        var actions = Assert.IsType<ActionSet>(parsed.Body[^1]).Actions;
        var submit = Assert.IsType<SubmitAction>(actions[0]);
        Assert.Equal(("mail.archive", CardActionStyle.Destructive, "m1"), (submit.Verb, submit.Style, submit.Data["id"]));
        Assert.False(Assert.IsType<OpenUrlAction>(actions[1]).Enabled);
    }

    [Fact]
    public void RichElementsWriteAndParseBack()
    {
        // Arrange
        var card = Card.Create()
            .Columns((Card.Create().Text("Name"), ColumnWidth.Auto), (Card.Create().Text("Status"), ColumnWidth.Weighted(2)))
            .Table(["Name", "Status"], ["Ada", "Ready"])
            .RichText(
                new TextRun("Read "),
                new TextRun("more") { Strong = true, Emphasis = true, Strikethrough = true, Underline = true, Code = true, Subtle = true })
            .Image(new Uri("https://images.example.com/chart.png"), "Performance chart", ImageSize.Medium)
            .Build();

        // Act
        var json = CardWriter.Write(card);

        // Assert
        var parsed = Assert.IsType<CardParseResult.Success>(CardParser.Parse(json)).Card;

        Assert.Equal(json, CardWriter.Write(parsed));
        var columns = Assert.IsType<ColumnSet>(parsed.Body[0]).Columns;
        Assert.Equal([ColumnWidth.Auto, ColumnWidth.Weighted(2)], columns.Select(column => column.Width));
        Assert.Equal(["Name", "Status"], columns.Select(column => Assert.IsType<TextBlock>(Assert.Single(column.Items)).Text));

        var table = Assert.IsType<Table>(parsed.Body[1]);
        Assert.True(table.FirstRowAsHeader);
        Assert.True(table.ShowGridLines);
        Assert.Equal("Ready", Assert.IsType<TextBlock>(Assert.Single(table.Rows[1].Cells[1].Items)).Text);

        var inlines = Assert.IsType<RichTextBlock>(parsed.Body[2]).Inlines;
        Assert.Equal(2, inlines.Length);
        Assert.Equal("Read ", inlines[0].Text);
        Assert.Equal("more", inlines[1].Text);
        Assert.Equal((true, true, true, true, true, true),
            (inlines[1].Strong, inlines[1].Emphasis, inlines[1].Strikethrough, inlines[1].Underline, inlines[1].Code, inlines[1].Subtle));
        Assert.Equal(new Image(new Uri("https://images.example.com/chart.png"), "Performance chart", ImageSize.Medium), parsed.Body[3]);
    }

    [Fact]
    public void RefusesACardThatOnlyHasFallbackText()
    {
        // Arrange
        var fallback = Assert.IsType<CardParseResult.Success>(CardParser.Parse(
            """{"type":"AdaptiveCard","version":"2.0","fallbackText":"Update","body":[]}""")).Card;

        // Act & Assert
        Assert.Throws<ArgumentException>(() => CardWriter.Write(fallback));
    }

    [Fact]
    public void WritesACardAtTheParserSizeLimit()
    {
        // Arrange
        var text = BoundaryText();
        var card = Card.Create().Text(text).Build();

        // Act
        var json = CardWriter.Write(card);

        // Assert
        Assert.Equal(Prefix + text + Suffix, json);
        Assert.IsType<CardParseResult.Success>(CardParser.Parse(json));
    }

    [Fact]
    public void RefusesACardTheParserWouldRejectAsTooLarge()
    {
        // Arrange
        var tooLarge = Card.Create().Text(BoundaryText() + "x").Build();

        // Act & Assert
        Assert.Throws<ArgumentException>(() => CardWriter.Write(tooLarge));
    }

    private const string Prefix = """{"type":"AdaptiveCard","version":"1.5","body":[{"type":"TextBlock","text":""" + "\"";
    private const string Suffix = "\"}]}";

    private static string BoundaryText() => new('x', CardParser.MaxJsonBytes - Prefix.Length - Suffix.Length);
}
