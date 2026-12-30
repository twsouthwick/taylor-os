using System.Text.Json;
using TayOs.Cards;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class CardParserTests
{
    private const string Text = """{"type":"TextBlock","text":"Hello"}""";

    [Theory]
    [InlineData("""{"type":"TextBlock","text":"\u003Cscript>alert(1)</script>"}""")]
    [InlineData("""{"type":"FactSet","facts":[{"title":"Name","value":"<!-- hidden -->"}]}""")]
    [InlineData("""{"type":"Media","fallback":{"type":"TextBlock","text":"<img src=x>"}}""")]
    public void RejectsHtmlInRenderableText(string element)
    {
        // Arrange
        var json = Payload(element);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(CardFailure.HtmlNotAllowed, result);
    }

    [Fact]
    public void RejectsHtmlInCardFallback()
    {
        // Arrange
        var json = Payload("", fallback: "<b>Not plain text</b>");

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(CardFailure.HtmlNotAllowed, result);
    }

    [Theory]
    [InlineData("1.6")]
    [InlineData("2.0")]
    [InlineData("0.5")]
    [InlineData("1.5.0")]
    [InlineData("garbage")]
    public void UnsupportedVersionWithoutFallbackIsAFailure(string version)
    {
        // Arrange
        var json = Payload(Text, version);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(CardFailure.UnsupportedVersion, result);
    }

    [Fact]
    public void NewerVersionUsesCardFallbackInsteadOfItsBody()
    {
        // Arrange
        var json = Payload(Text, "2.0", "Update your client");

        // Act
        var result = CardParser.Parse(json);

        // Assert
        var card = ParsedCard(result);
        Assert.True(card.UsesFallback);
        Assert.Equal("Update your client", card.FallbackText);
        Assert.Empty(card.Body);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void EnforcesUtf8SizeAtTheBoundary(int extraBytes)
    {
        // Arrange
        var json = Payload(Text);
        var padding = CardParser.MaxJsonBytes - json.Length;
        var sized = json.Replace("Hello", "\u00e9ello", StringComparison.Ordinal) + new string(' ', padding - 1 + extraBytes);

        // Act
        var result = CardParser.Parse(sized);

        // Assert
        if (extraBytes == 0)
            Assert.Single(ParsedCard(result).Body);
        else
            AssertFailure(CardFailure.TooLarge, result);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public void EnforcesElementCountThroughFallbacksAndIgnoredElements(int extraElements, bool ignored)
    {
        // Arrange
        var elements = string.Join(",", Enumerable.Repeat(Text, CardParser.MaxElements + (ignored ? 0 : extraElements)));
        var json = Payload(ignored ? $$"""{"type":"Carousel","pages":[{{elements}}],"fallback":"drop"}""" : elements);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        if (extraElements == 0)
            Assert.Equal(CardParser.MaxElements, ParsedCard(result).Body.Length);
        else
            AssertFailure(CardFailure.TooManyElements, result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void EnforcesRenderedDepthAtTheBoundary(int extraLevels)
    {
        // Arrange
        var element = Text;
        for (var i = 1; i < CardParser.MaxElementDepth + extraLevels; i++)
            element = $$"""{"type":"Container","items":[{{element}}]}""";
        var json = Payload(element);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        if (extraLevels == 0)
            Assert.Single(ParsedCard(result).Body);
        else
            AssertFailure(CardFailure.TooDeep, result);
    }

    [Fact]
    public void EnforcesJsonDepthEvenForIgnoredContent()
    {
        // Arrange
        var ignored = new string('[', CardParser.MaxJsonDepth) + "0" + new string(']', CardParser.MaxJsonDepth);
        var json = Payload($$"""{"type":"Media","ignored":{{ignored}},"fallback":"drop"}""");

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(CardFailure.TooDeep, result);
    }

    [Theory]
    [InlineData("""{"type":"Media"}""")]
    [InlineData("""{"type":"TextBlock","text":"Hi","requires":{"unknown":"1.0"}}""")]
    public void UnsupportedElementWithoutFallbackFails(string element)
    {
        // Arrange
        var json = Payload(element);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(CardFailure.UnsupportedElement, result);
    }

    [Fact]
    public void ReplacesDropsAndPropagatesUnsupportedElementsToTheirNearestFallback()
    {
        // Arrange
        var json = Payload("""
            {"type":"Container","items":[{"type":"Media"}],
             "fallback":{"type":"TextBlock","text":"Replacement"}},
            {"type":"Input.Text","fallback":"drop"},
            {"type":"Media","fallback":{"type":"Media","fallback":{"type":"TextBlock","text":"Chain"}}},
            {"type":"TextBlock","text":"Hidden","isVisible":false}
            """, fallback: "Entire card");

        // Act
        var result = CardParser.Parse(json);

        // Assert
        var card = ParsedCard(result);
        Assert.False(card.UsesFallback);
        Assert.Collection(card.Body,
            first => Assert.Equal("Replacement", Assert.IsType<TextBlock>(first).Text),
            second => Assert.Equal("Chain", Assert.IsType<TextBlock>(second).Text));
    }

    [Fact]
    public void UnhandledNestedElementFallsBackForTheWholeCard()
    {
        // Arrange
        var json = Payload(Text + """,{"type":"Container","items":[{"type":"Media"}]}""", fallback: "Entire card");

        // Act
        var result = CardParser.Parse(json);

        // Assert
        var card = ParsedCard(result);
        Assert.True(card.UsesFallback);
        Assert.Empty(card.Body);
        Assert.Equal("Entire card", card.FallbackText);
    }

    [Theory]
    [InlineData("""{"type":"TextBlock","text":"\uD800"}""", CardFailure.InvalidJson)]
    [InlineData("""{"type":"TextBlock","text":"Hi","text":"Again"}""", CardFailure.InvalidJson)]
    [InlineData("""{"type":"FactSet","facts":[42]}""", CardFailure.InvalidCard)]
    [InlineData("""{"type":"Container","items":null}""", CardFailure.InvalidCard)]
    [InlineData("""{"type":"Media","fallback":false}""", CardFailure.InvalidCard)]
    public void MalformedInputsReturnTypedFailures(string element, CardFailure failure)
    {
        // Arrange
        var json = Payload(element);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(failure, result);
    }

    [Fact]
    public void BuiltCardsKeepOriginalInputsAfterTheBuilderChanges()
    {
        // Arrange
        Fact[] facts = [new("Name", "Original")];
        var nested = Card.Create().Facts(facts);
        var builder = Card.Create().Container(nested, ContainerStyle.Good);
        var card = builder.Build("Fallback");

        // Act
        facts[0] = new("Name", "Mutated");
        nested.Text("Mutated");
        builder.Text("Mutated");

        // Assert
        var container = Assert.IsType<Container>(Assert.Single(card.Body));
        Assert.Equal("Original", Assert.Single(Assert.IsType<FactSet>(Assert.Single(container.Items)).Facts).Value);
    }

    [Fact]
    public void BuilderRejectsHtmlInText()
    {
        // Arrange
        var builder = Card.Create();

        // Act & Assert
        Assert.Throws<ArgumentException>(() => builder.Text("<b>Not allowed</b>"));
    }

    [Fact]
    public void ReadsLinksAndVerbActionsFromActionSetsAndTheCard()
    {
        // Arrange
        const string json = """
            { "type":"AdaptiveCard", "version":"1.5",
              "body":[{"type":"ActionSet","actions":[
                {"type":"Action.OpenUrl","title":"Open","url":"https://example.com/a?b=1"},
                {"type":"Action.Execute","title":"Archive","verb":"mail.archive","style":"destructive",
                 "data":{"id":"m-1","count":3,"flag":true}}]}],
              "actions":[
                {"type":"Action.Submit","title":"Snooze","verb":"mail.snooze","isEnabled":false},
                {"type":"Action.ShowCard","title":"More","card":{"type":"AdaptiveCard","body":[]}},
                {"type":"Action.ToggleVisibility","title":"Swap","fallback":{"type":"Action.OpenUrl","title":"Docs","url":"https://example.com/docs"}},
                {"type":"Action.Submit","title":"No verb"}] }
            """;

        // Act
        var result = CardParser.Parse(json);

        // Assert
        var card = ParsedCard(result);
        var body = Assert.IsType<ActionSet>(card.Body[0]);
        var open = Assert.IsType<OpenUrlAction>(body.Actions[0]);
        Assert.Equal(new Uri("https://example.com/a?b=1"), open.Url);
        var archive = Assert.IsType<SubmitAction>(body.Actions[1]);
        Assert.Equal(("mail.archive", CardActionStyle.Destructive), (archive.Verb, archive.Style));
        Assert.Equal(["count=3", "flag=true", "id=m-1"], archive.Data.OrderBy(e => e.Key).Select(e => $"{e.Key}={e.Value}"));

        var trailing = Assert.IsType<ActionSet>(card.Body[1]);
        Assert.Collection(trailing.Actions,
            snooze => Assert.False(Assert.IsType<SubmitAction>(snooze).Enabled),
            docs => Assert.Equal("Docs", Assert.IsType<OpenUrlAction>(docs).Title));
    }

    [Theory]
    [InlineData("http://example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hi")]
    [InlineData("/relative")]
    [InlineData("https://user:secret@example.com")]
    [InlineData("HTTPS:")]
    public void RejectsLinksThatAreNotPlainHttps(string url)
    {
        // Arrange
        var json = Payload(Actions($$"""{"type":"Action.OpenUrl","title":"Go","url":{{JsonSerializer.Serialize(url)}}}"""));

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(CardFailure.UnsafeUrl, result);
    }

    [Theory]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"Mail.Archive"}""", CardFailure.InvalidAction)]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"mail archive"}""", CardFailure.InvalidAction)]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"mail.archive\n"}""", CardFailure.InvalidAction)]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"go","data":{"key\n":"x"}}""", CardFailure.InvalidActionData)]
    [InlineData("""{"type":"Action.Execute","verb":"mail.archive"}""", CardFailure.InvalidAction)]
    [InlineData("""{"type":"Action.Execute","title":"<b>Go</b>","verb":"mail.archive"}""", CardFailure.HtmlNotAllowed)]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"go","data":"text"}""", CardFailure.InvalidActionData)]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"go","data":{"nested":{"a":1}}}""", CardFailure.InvalidActionData)]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"go","data":{"list":[1]}}""", CardFailure.InvalidActionData)]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"go","data":{"none":null}}""", CardFailure.InvalidActionData)]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"go","data":{"bad key":"x"}}""", CardFailure.InvalidActionData)]
    [InlineData("""{"type":"Action.Execute","title":"Go","verb":"go","data":{"line":"a\nb"}}""", CardFailure.InvalidActionData)]
    public void RejectsInvalidVerbsTitlesAndPayloads(string action, CardFailure failure)
    {
        // Arrange
        var json = Payload(Actions(action));

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(failure, result);
    }

    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(1, 0, CardFailure.InvalidActionData)]
    [InlineData(0, 1, CardFailure.InvalidActionData)]
    public void BoundsActionPayloadEntriesAndValueLengths(int extraEntries, int extraLength, CardFailure? failure)
    {
        // Arrange
        var entries = extraLength > 0 ? 1 : CardActionRules.MaxDataEntries + extraEntries;
        var length = extraEntries > 0 ? 1 : CardActionRules.MaxDataValueLength + extraLength;
        var data = "{" + string.Join(",", Enumerable.Range(0, entries)
            .Select(i => $"\"k{i}\":\"{new string('v', length)}\"")) + "}";
        var json = Payload(Actions(Submit(data)));

        // Act
        var result = CardParser.Parse(json);

        // Assert
        if (failure is { } reason)
            AssertFailure(reason, result);
        else
        {
            var actionSet = Assert.IsType<ActionSet>(Assert.Single(ParsedCard(result).Body));
            Assert.Equal(entries, Assert.IsType<SubmitAction>(Assert.Single(actionSet.Actions)).Data.Count);
        }
    }

    [Fact]
    public void RejectsActionSetsWithTooManyActions()
    {
        // Arrange
        var json = Payload(Actions(string.Join(",", Enumerable.Repeat(Submit("{}"), CardActionRules.MaxActionsPerSet + 1))));

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(CardFailure.TooManyElements, result);
    }

    [Fact]
    public void BuilderKeepsValidActionsInAnActionSet()
    {
        // Arrange
        var builder = Card.Create().ActionSet(
            CardAction.OpenUrl("Open", new Uri("https://example.com")),
            CardAction.Submit("Archive", "mail.archive", new Dictionary<string, string> { ["id"] = "m-1" }));

        // Act
        var card = builder.Build();

        // Assert
        Assert.Equal(2, Assert.IsType<ActionSet>(Assert.Single(card.Body)).Actions.Length);
    }

    [Fact]
    public void ActionFactoryRejectsNonHttpsLinks()
    {
        // Arrange
        var url = new Uri("http://example.com");

        // Act & Assert
        Assert.Throws<ArgumentException>(() => CardAction.OpenUrl("Open", url));
    }

    [Theory]
    [InlineData("Not A Verb", 0)]
    [InlineData("go", 257)]
    public void SubmitActionFactoryRejectsInvalidVerbsAndOversizedData(string verb, int valueLength)
    {
        // Arrange
        var data = valueLength == 0 ? null : new Dictionary<string, string> { ["k"] = new('v', valueLength) };

        // Act & Assert
        Assert.Throws<ArgumentException>(() => CardAction.Submit("Go", verb, data));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuilderRejectsInvalidActionsAddedDirectly(bool submit)
    {
        // Arrange
        var builder = Card.Create();
        CardAction action = submit
            ? new SubmitAction("Go", "go", System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add("k", "a\u0000"))
            : new OpenUrlAction("Open", new Uri("ftp://example.com"));

        // Act & Assert
        Assert.Throws<ArgumentException>(() => builder.ActionSet(action));
    }

    [Fact]
    public void BuilderRejectsAnEmptyActionSet()
    {
        // Arrange
        var builder = Card.Create();

        // Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.ActionSet());
    }

    [Fact]
    public void ReadsColumnsTablesRichTextAndImages()
    {
        // Arrange
        var json = Payload("""
            {"type":"ColumnSet","columns":[
                {"type":"Column","width":"auto","items":[{"type":"TextBlock","text":"Left"}]},
                {"width":2,"style":"good","items":[{"type":"TextBlock","text":"Right"}]},
                {"type":"Column","width":"40px","items":[]},
                {"type":"Column","isVisible":false,"items":[]}]},
            {"type":"Table","columns":[{"width":1},{"width":2}],"showGridLines":false,"rows":[
                {"type":"TableRow","cells":[{"type":"TableCell","items":[{"type":"TextBlock","text":"Name"}]}]},
                {"cells":[{"items":[{"type":"TextBlock","text":"Ada"}]},{"items":[]}]}]},
            {"type":"RichTextBlock","inlines":["Plain ",
                {"type":"TextRun","text":"bold","weight":"bolder","italic":true,"color":"attention"},
                {"type":"TextRun","text":"x()","fontType":"monospace","strikethrough":true,"isSubtle":true}]},
            {"type":"Image","url":"https://images.example.com/a.png","altText":"Chart","size":"medium"}
            """);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        var card = ParsedCard(result);
        var columns = Assert.IsType<ColumnSet>(card.Body[0]).Columns;
        Assert.Equal([ColumnWidth.Auto, ColumnWidth.Weighted(2), ColumnWidth.Auto], columns.Select(c => c.Width));
        Assert.Equal(ContainerStyle.Good, columns[1].Style);
        Assert.Equal("Right", Assert.IsType<TextBlock>(Assert.Single(columns[1].Items)).Text);

        var table = Assert.IsType<Table>(card.Body[1]);
        Assert.Equal((true, false, 2), (table.FirstRowAsHeader, table.ShowGridLines, table.Rows.Length));
        Assert.Equal("Ada", Assert.IsType<TextBlock>(Assert.Single(table.Rows[1].Cells[0].Items)).Text);

        var runs = Assert.IsType<RichTextBlock>(card.Body[2]).Inlines;
        Assert.Equal(new TextRun("Plain "), runs[0]);
        Assert.Equal(new TextRun("bold") { Strong = true, Emphasis = true }, runs[1]);
        Assert.Equal(new TextRun("x()") { Code = true, Strikethrough = true, Subtle = true }, runs[2]);

        Assert.Equal(new Image(new Uri("https://images.example.com/a.png"), "Chart", ImageSize.Medium), card.Body[3]);
    }

    [Theory]
    [InlineData("""{"type":"Image","url":"http://example.com/pixel.gif","altText":"Pixel"}""", CardFailure.UnsafeUrl)]
    [InlineData("""{"type":"Image","url":"data:image/gif;base64,R0lGODlhAQABAAAAACw=","altText":"Pixel"}""", CardFailure.UnsafeUrl)]
    [InlineData("""{"type":"Image","url":"javascript:alert(1)","altText":"Pixel"}""", CardFailure.UnsafeUrl)]
    [InlineData("""{"type":"Image","url":"//example.com/pixel.gif","altText":"Pixel"}""", CardFailure.UnsafeUrl)]
    [InlineData("""{"type":"Image","url":"https://user:pw@example.com/pixel.gif","altText":"Pixel"}""", CardFailure.UnsafeUrl)]
    [InlineData("""{"type":"Image","url":"https://example.com/a.png"}""", CardFailure.MissingAltText)]
    [InlineData("""{"type":"Image","url":"https://example.com/a.png","altText":"  "}""", CardFailure.MissingAltText)]
    [InlineData("""{"type":"Image","url":"https://example.com/a.png","altText":"<b>x</b>"}""", CardFailure.HtmlNotAllowed)]
    [InlineData("""{"type":"Image","altText":"Chart"}""", CardFailure.InvalidCard)]
    [InlineData("""{"type":"RichTextBlock","inlines":["<i>no</i>"]}""", CardFailure.HtmlNotAllowed)]
    [InlineData("""{"type":"RichTextBlock","inlines":[{"type":"TextRun","text":"<script>"}]}""", CardFailure.HtmlNotAllowed)]
    [InlineData("""{"type":"RichTextBlock"}""", CardFailure.InvalidCard)]
    [InlineData("""{"type":"RichTextBlock","inlines":[42]}""", CardFailure.InvalidCard)]
    [InlineData("""{"type":"ColumnSet","columns":[{"type":"Container","items":[]}]}""", CardFailure.InvalidCard)]
    [InlineData("""{"type":"ColumnSet","columns":[{"width":true,"items":[]}]}""", CardFailure.InvalidCard)]
    [InlineData("""{"type":"Table","rows":[{"cells":[42]}]}""", CardFailure.InvalidCard)]
    [InlineData("""{"type":"Table","rows":[{"cells":[{"items":[{"type":"TextBlock","text":"<b>"}]}]}]}""", CardFailure.HtmlNotAllowed)]
    public void RejectsUnsafeOrInvalidRichElements(string element, CardFailure failure)
    {
        // Arrange
        var json = Payload(element);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(failure, result);
    }

    [Fact]
    public void UnsupportedContentInColumnsCellsOrInlinesUsesTheElementFallback()
    {
        // Arrange
        var json = Payload("""
            {"type":"ColumnSet","columns":[{"items":[{"type":"Media"}]}],"fallback":{"type":"TextBlock","text":"Columns"}},
            {"type":"Table","rows":[{"cells":[{"items":[{"type":"Media"}]}]}],"fallback":{"type":"TextBlock","text":"Table"}},
            {"type":"RichTextBlock","inlines":[{"type":"Mention","text":"x"}],"fallback":"drop"}
            """);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        var card = ParsedCard(result);
        Assert.Equal(["Columns", "Table"], card.Body.Select(e => Assert.IsType<TextBlock>(e).Text));
    }

    [Fact]
    public void ColumnsAndCellsUseTheirOwnFallbacksAndKeepValidSiblings()
    {
        // Arrange
        var json = Payload("""
            {"type":"ColumnSet","columns":[
                {"items":[{"type":"Media"}],"fallback":"drop"},
                {"items":[{"type":"Media"}],"fallback":{"type":"Column","width":"auto","items":[{"type":"TextBlock","text":"Replaced"}]}},
                {"items":[{"type":"TextBlock","text":"Kept"}]}]},
            {"type":"Table","rows":[{"cells":[
                {"items":[{"type":"Media"}],"fallback":{"items":[{"type":"TextBlock","text":"Cell"}]}},
                {"items":[{"type":"Media"}],"fallback":"drop"},
                {"items":[{"type":"TextBlock","text":"Next"}]}]}]}
            """);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        var card = ParsedCard(result);
        var columns = Assert.IsType<ColumnSet>(card.Body[0]).Columns;
        Assert.Equal(["Replaced", "Kept"], columns.Select(c => Assert.IsType<TextBlock>(Assert.Single(c.Items)).Text));
        Assert.True(columns[0].Width.IsAuto);
        Assert.Equal(["Cell", "Next"], Assert.Single(Assert.IsType<Table>(card.Body[1]).Rows).Cells
            .Select(c => Assert.IsType<TextBlock>(Assert.Single(c.Items)).Text));
    }

    [Theory]
    [InlineData("""{"type":"ColumnSet","fallback":"drop","columns":[{"items":[{"type":"Media"}]},{"items":[{"type":"TextBlock","text":"<b>"}]}]}""")]
    [InlineData("""{"type":"Table","fallback":"drop","rows":[{"cells":[{"items":[{"type":"Media"}]},{"items":[{"type":"TextBlock","text":"<b>"}]}]}]}""")]
    [InlineData("""{"type":"RichTextBlock","fallback":"drop","inlines":[{"type":"Mention"},"<b>"]}""")]
    [InlineData("""{"type":"ColumnSet","columns":[{"items":[{"type":"TextBlock","text":"ok"}],"fallback":{"items":[{"type":"TextBlock","text":"<b>"}]}}]}""")]
    public void ValidatesEveryChildBeforeFallingBack(string element)
    {
        // Arrange
        var json = Payload(element);

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(CardFailure.HtmlNotAllowed, result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void CountsUntypedRowsAndCellsTowardTheElementLimit(int extraCells)
    {
        // Arrange
        var cells = string.Join(",", Enumerable.Repeat("""{"items":[]}""", CardParser.MaxElements - 2 + extraCells));
        var json = Payload($$"""{"type":"Table","rows":[{"cells":[{{cells}}]}]}""");

        // Act
        var result = CardParser.Parse(json);

        // Assert
        if (extraCells == 0)
            Assert.Single(ParsedCard(result).Body);
        else
            AssertFailure(CardFailure.TooManyElements, result);
    }

    [Fact]
    public void CountsUntypedInlinesTowardTheElementLimit()
    {
        // Arrange
        var inlines = string.Join(",", Enumerable.Repeat("\"a\"", CardParser.MaxElements));
        var json = Payload($$"""{"type":"RichTextBlock","inlines":[{{inlines}}]}""");

        // Act
        var result = CardParser.Parse(json);

        // Assert
        AssertFailure(CardFailure.TooManyElements, result);
    }

    [Fact]
    public void BuilderKeepsValidRichElements()
    {
        // Arrange
        var builder = Card.Create()
            .Columns((Card.Create().Text("A"), ColumnWidth.Auto), (Card.Create().Text("B"), ColumnWidth.Weighted(3)))
            .Table(["Name", "Role"], ["Ada", "Engineer"])
            .RichText(new TextRun("Hi") { Strong = true })
            .Image(new Uri("https://images.example.com/a.png"), "Chart", ImageSize.Small);

        // Act
        var card = builder.Build();

        // Assert
        Assert.Equal(2, Assert.IsType<ColumnSet>(card.Body[0]).Columns.Length);
        Assert.Equal("Engineer", Assert.IsType<TextBlock>(Assert.IsType<Table>(card.Body[1]).Rows[1].Cells[1].Items[0]).Text);
    }

    [Theory]
    [InlineData("http://example.com/a.png", "Chart")]
    [InlineData("https://example.com/a.png", " ")]
    public void BuilderRejectsImagesWithUnsafeUrlsOrMissingAltText(string url, string alt)
    {
        // Arrange
        var builder = Card.Create();
        var source = new Uri(url);

        // Act & Assert
        Assert.Throws<ArgumentException>(() => builder.Image(source, alt));
    }

    [Fact]
    public void BuilderRejectsHtmlInRichText()
    {
        // Arrange
        var builder = Card.Create();

        // Act & Assert
        Assert.Throws<ArgumentException>(() => builder.RichText(new TextRun("<b>")));
    }

    [Fact]
    public void BuilderRejectsHtmlInTableHeaders()
    {
        // Arrange
        var builder = Card.Create();

        // Act & Assert
        Assert.Throws<ArgumentException>(() => builder.Table(["<i>"]));
    }

    [Fact]
    public void AColumnCannotHaveZeroWeight()
    {
        // Arrange

        // Act & Assert
        Assert.Throws<ArgumentOutOfRangeException>(() => ColumnWidth.Weighted(0));
    }

    [Fact]
    public void BuilderRejectsACardWithTooManyTableRows()
    {
        // Arrange
        var builder = Card.Create().Table(["A"], [.. Enumerable.Repeat<IReadOnlyList<string>>(["x"], CardParser.MaxElements)]);

        // Act & Assert
        Assert.Throws<InvalidOperationException>(() => builder.Build());
    }

    [Theory]
    [InlineData("https://images.example.com/a.png", "https://proxy.test/img?k=1&url=https%3A%2F%2Fimages.example.com%2Fa.png")]
    [InlineData("https://IMAGES.example.com:8443/a.png", "https://proxy.test/img?k=1&url=https%3A%2F%2Fimages.example.com%3A8443%2Fa.png")]
    [InlineData("https://cdn.trusted.test/a.png", "https://proxy.test/img?k=1&url=https%3A%2F%2Fcdn.trusted.test%2Fa.png")]
    [InlineData("https://trusted.test/a.png", null)]
    [InlineData("https://images.example.com.evil.test/a.png", null)]
    [InlineData("http://images.example.com/a.png", null)]
    public void ImagePolicyProxiesOnlyListedHosts(string source, string? expected)
    {
        // Arrange
        var policy = new CardImagePolicy(["images.example.com", "*.trusted.test"], new Uri("https://proxy.test/img?k=1"));
        var url = new Uri(source);

        // Act
        var resolved = policy.Resolve(url);

        // Assert
        Assert.Equal(expected, resolved?.AbsoluteUri);
    }

    [Theory]
    [InlineData(null, null, "https://example.com/pixel.gif", null)]
    [InlineData("images.example.com", null, "https://tracker.test/pixel.gif", null)]
    [InlineData("a.test", null, "https://a.test/", "https://a.test/")]
    [InlineData("", "https://proxy.test/", "https://a.test/", null)]
    public void ImagePolicyBlocksUnlistedHostsEvenWithAProxy(string? host, string? proxy, string source, string? expected)
    {
        // Arrange
        var policy = host is null ? CardImagePolicy.BlockAll
            : new CardImagePolicy(host.Length == 0 ? [] : [host], proxy is null ? null : new Uri(proxy));
        var url = new Uri(source);

        // Act
        var resolved = policy.Resolve(url);

        // Assert
        Assert.Equal(expected, resolved?.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://example.com/", null)]
    [InlineData("*", null)]
    [InlineData(null, "http://proxy.test/")]
    public void ImagePolicyRejectsBadConfiguration(string? host, string? proxy)
    {
        // Arrange
        string[] hosts = host is null ? [] : [host];
        var proxyUrl = proxy is null ? null : new Uri(proxy);

        // Act & Assert
        Assert.Throws<ArgumentException>(() => new CardImagePolicy(hosts, proxyUrl));
    }

    private static string Actions(string actions) => $$"""{"type":"ActionSet","actions":[{{actions}}]}""";

    private static string Submit(string data) => $$"""{"type":"Action.Execute","title":"Go","verb":"go","data":{{data}}}""";

    private static Card ParsedCard(CardParseResult result) => Assert.IsType<CardParseResult.Success>(result).Card;

    private static void AssertFailure(CardFailure expected, CardParseResult result) =>
        Assert.Equal(expected, Assert.IsType<CardParseResult.Failure>(result).Reason);

    private static string Payload(string body, string version = "1.5", string? fallback = null) =>
        $$"""{ "type":"AdaptiveCard", "version":"{{version}}", "body":[{{body}}], "fallbackText":{{JsonSerializer.Serialize(fallback ?? "")}} }""";
}
