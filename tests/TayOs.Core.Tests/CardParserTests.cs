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
    public void RejectsHtmlInRenderableText(string element) =>
        AssertFailure(CardFailure.HtmlNotAllowed, Payload(element));

    [Fact]
    public void RejectsHtmlInCardFallback() =>
        AssertFailure(CardFailure.HtmlNotAllowed, Payload("", fallback: "<b>Not plain text</b>"));

    [Theory]
    [InlineData("1.6")]
    [InlineData("2.0")]
    [InlineData("0.5")]
    [InlineData("1.5.0")]
    [InlineData("garbage")]
    public void UnsupportedVersionWithoutFallbackIsAFailure(string version) =>
        AssertFailure(CardFailure.UnsupportedVersion, Payload(Text, version));

    [Fact]
    public void NewerVersionUsesCardFallbackInsteadOfItsBody()
    {
        var card = Parse(Payload(Text, "2.0", "Update your client"));
        Assert.True(card.UsesFallback);
        Assert.Equal("Update your client", card.FallbackText);
        Assert.Empty(card.Body);
    }

    [Fact]
    public void EnforcesUtf8SizeAtTheBoundary()
    {
        var json = Payload(Text);
        var padding = CardParser.MaxJsonBytes - json.Length;
        var sized = json.Replace("Hello", "\u00e9ello", StringComparison.Ordinal) + new string(' ', padding - 1);
        Assert.Single(Parse(sized).Body);
        AssertFailure(CardFailure.TooLarge, sized + " ");
    }

    [Fact]
    public void EnforcesElementCountThroughFallbacksAndIgnoredElements()
    {
        var elements = string.Join(",", Enumerable.Repeat(Text, CardParser.MaxElements));
        Assert.Equal(CardParser.MaxElements, Parse(Payload(elements)).Body.Length);
        AssertFailure(CardFailure.TooManyElements, Payload(elements + "," + Text));
        AssertFailure(CardFailure.TooManyElements,
            Payload($$"""{"type":"Carousel","pages":[{{elements}}],"fallback":"drop"}"""));
    }

    [Fact]
    public void EnforcesBothRenderedDepthAndUnknownJsonDepth()
    {
        var element = Text;
        for (var i = 1; i < CardParser.MaxElementDepth; i++)
            element = $$"""{"type":"Container","items":[{{element}}]}""";

        Assert.Single(Parse(Payload(element)).Body);
        AssertFailure(CardFailure.TooDeep, Payload($$"""{"type":"Container","items":[{{element}}]}"""));
        var ignored = new string('[', CardParser.MaxJsonDepth) + "0" + new string(']', CardParser.MaxJsonDepth);
        AssertFailure(CardFailure.TooDeep, Payload($$"""{"type":"Media","ignored":{{ignored}},"fallback":"drop"}"""));
    }

    [Theory]
    [InlineData("""{"type":"Media"}""")]
    [InlineData("""{"type":"TextBlock","text":"Hi","requires":{"unknown":"1.0"}}""")]
    public void UnsupportedElementWithoutFallbackFails(string element) =>
        AssertFailure(CardFailure.UnsupportedElement, Payload(element));

    [Fact]
    public void ReplacesDropsAndPropagatesUnsupportedElementsToTheirNearestFallback()
    {
        var card = Parse(Payload("""
            {"type":"Container","items":[{"type":"Media"}],
             "fallback":{"type":"TextBlock","text":"Replacement"}},
            {"type":"Input.Text","fallback":"drop"},
            {"type":"Media","fallback":{"type":"Media","fallback":{"type":"TextBlock","text":"Chain"}}},
            {"type":"TextBlock","text":"Hidden","isVisible":false}
            """, fallback: "Entire card"));

        Assert.False(card.UsesFallback);
        Assert.Collection(card.Body,
            first => Assert.Equal("Replacement", Assert.IsType<TextBlock>(first).Text),
            second => Assert.Equal("Chain", Assert.IsType<TextBlock>(second).Text));
    }

    [Fact]
    public void UnhandledNestedElementFallsBackForTheWholeCard()
    {
        var card = Parse(Payload(Text + """,{"type":"Container","items":[{"type":"Media"}]}""",
            fallback: "Entire card"));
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
    public void MalformedInputsReturnTypedFailures(string element, CardFailure failure) =>
        AssertFailure(failure, Payload(element));

    [Fact]
    public void BuilderSnapshotsInputsAndRejectsHtml()
    {
        Fact[] facts = [new("Name", "Original")];
        var nested = Card.Create().Facts(facts);
        var builder = Card.Create().Container(nested, ContainerStyle.Good);
        var card = builder.Build("Fallback");
        facts[0] = new("Name", "Mutated");
        nested.Text("Mutated");
        builder.Text("Mutated");

        var container = Assert.IsType<Container>(Assert.Single(card.Body));
        Assert.Equal("Original", Assert.Single(Assert.IsType<FactSet>(Assert.Single(container.Items)).Facts).Value);
        Assert.Throws<ArgumentException>(() => Card.Create().Text("<b>Not allowed</b>"));
    }

    [Fact]
    public void ReadsLinksAndVerbActionsFromActionSetsAndTheCard()
    {
        var card = Parse("""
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
            """);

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
    public void RejectsLinksThatAreNotPlainHttps(string url) =>
        AssertFailure(CardFailure.UnsafeUrl, Payload(Actions($$"""{"type":"Action.OpenUrl","title":"Go","url":{{JsonSerializer.Serialize(url)}}}""")));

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
    public void RejectsInvalidVerbsTitlesAndPayloads(string action, CardFailure failure) =>
        AssertFailure(failure, Payload(Actions(action)));

    [Fact]
    public void BoundsPayloadAndActionCounts()
    {
        string Data(int entries, int length) => "{" + string.Join(",", Enumerable.Range(0, entries)
            .Select(i => $"\"k{i}\":\"{new string('v', length)}\"")) + "}";
        string Submit(string data) => $$"""{"type":"Action.Execute","title":"Go","verb":"go","data":{{data}}}""";

        Assert.Equal(CardActionRules.MaxDataEntries, Assert.IsType<SubmitAction>(Assert.Single(Assert.IsType<ActionSet>(
            Assert.Single(Parse(Payload(Actions(Submit(Data(CardActionRules.MaxDataEntries, CardActionRules.MaxDataValueLength))))).Body)).Actions)).Data.Count);
        AssertFailure(CardFailure.InvalidActionData, Payload(Actions(Submit(Data(CardActionRules.MaxDataEntries + 1, 1)))));
        AssertFailure(CardFailure.InvalidActionData, Payload(Actions(Submit(Data(1, CardActionRules.MaxDataValueLength + 1)))));
        AssertFailure(CardFailure.TooManyElements, Payload(Actions(string.Join(",",
            Enumerable.Repeat(Submit("{}"), CardActionRules.MaxActionsPerSet + 1)))));
    }

    [Fact]
    public void BuilderValidatesActionsLikeTheParser()
    {
        var card = Card.Create().ActionSet(
            CardAction.OpenUrl("Open", new Uri("https://example.com")),
            CardAction.Submit("Archive", "mail.archive", new Dictionary<string, string> { ["id"] = "m-1" })).Build();
        Assert.Equal(2, Assert.IsType<ActionSet>(Assert.Single(card.Body)).Actions.Length);

        Assert.Throws<ArgumentException>(() => CardAction.OpenUrl("Open", new Uri("http://example.com")));
        Assert.Throws<ArgumentException>(() => CardAction.Submit("Go", "Not A Verb"));
        Assert.Throws<ArgumentException>(() => CardAction.Submit("Go", "go", new Dictionary<string, string> { ["k"] = new('v', 257) }));
        Assert.Throws<ArgumentException>(() => Card.Create().ActionSet(new OpenUrlAction("Open", new Uri("ftp://example.com"))));
        Assert.Throws<ArgumentException>(() => Card.Create().ActionSet(
            new SubmitAction("Go", "go", System.Collections.Immutable.ImmutableDictionary<string, string>.Empty.Add("k", "a\u0000"))));
        Assert.Throws<ArgumentOutOfRangeException>(() => Card.Create().ActionSet());
    }

    [Fact]
    public void ReadsColumnsTablesRichTextAndImages()
    {
        var card = Parse(Payload("""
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
            """));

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
    public void RejectsUnsafeOrInvalidRichElements(string element, CardFailure failure) =>
        AssertFailure(failure, Payload(element));

    [Fact]
    public void UnsupportedContentInColumnsCellsOrInlinesUsesTheElementFallback()
    {
        var card = Parse(Payload("""
            {"type":"ColumnSet","columns":[{"items":[{"type":"Media"}]}],"fallback":{"type":"TextBlock","text":"Columns"}},
            {"type":"Table","rows":[{"cells":[{"items":[{"type":"Media"}]}]}],"fallback":{"type":"TextBlock","text":"Table"}},
            {"type":"RichTextBlock","inlines":[{"type":"Mention","text":"x"}],"fallback":"drop"}
            """));

        Assert.Equal(["Columns", "Table"], card.Body.Select(e => Assert.IsType<TextBlock>(e).Text));
    }

    [Fact]
    public void ColumnsAndCellsUseTheirOwnFallbacksAndKeepValidSiblings()
    {
        var card = Parse(Payload("""
            {"type":"ColumnSet","columns":[
                {"items":[{"type":"Media"}],"fallback":"drop"},
                {"items":[{"type":"Media"}],"fallback":{"type":"Column","width":"auto","items":[{"type":"TextBlock","text":"Replaced"}]}},
                {"items":[{"type":"TextBlock","text":"Kept"}]}]},
            {"type":"Table","rows":[{"cells":[
                {"items":[{"type":"Media"}],"fallback":{"items":[{"type":"TextBlock","text":"Cell"}]}},
                {"items":[{"type":"Media"}],"fallback":"drop"},
                {"items":[{"type":"TextBlock","text":"Next"}]}]}]}
            """));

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
    public void ValidatesEveryChildBeforeFallingBack(string element) =>
        AssertFailure(CardFailure.HtmlNotAllowed, Payload(element));

    [Fact]
    public void CountsColumnsRowsCellsAndInlinesWithoutTypes()
    {
        var cells = string.Join(",", Enumerable.Repeat("""{"items":[]}""", CardParser.MaxElements - 2));
        Assert.Single(Parse(Payload($$"""{"type":"Table","rows":[{"cells":[{{cells}}]}]}""")).Body);
        AssertFailure(CardFailure.TooManyElements, Payload($$"""{"type":"Table","rows":[{"cells":[{{cells}},{"items":[]}]}]}"""));
        var inlines = string.Join(",", Enumerable.Repeat("\"a\"", CardParser.MaxElements));
        AssertFailure(CardFailure.TooManyElements, Payload($$"""{"type":"RichTextBlock","inlines":[{{inlines}}]}"""));
    }

    [Fact]
    public void BuilderValidatesRichElementsLikeTheParser()
    {
        var card = Card.Create()
            .Columns((Card.Create().Text("A"), ColumnWidth.Auto), (Card.Create().Text("B"), ColumnWidth.Weighted(3)))
            .Table(["Name", "Role"], ["Ada", "Engineer"])
            .RichText(new TextRun("Hi") { Strong = true })
            .Image(new Uri("https://images.example.com/a.png"), "Chart", ImageSize.Small)
            .Build();

        Assert.Equal(2, Assert.IsType<ColumnSet>(card.Body[0]).Columns.Length);
        Assert.Equal("Engineer", Assert.IsType<TextBlock>(Assert.IsType<Table>(card.Body[1]).Rows[1].Cells[1].Items[0]).Text);
        Assert.Throws<ArgumentException>(() => Card.Create().Image(new Uri("http://example.com/a.png"), "Chart"));
        Assert.Throws<ArgumentException>(() => Card.Create().Image(new Uri("https://example.com/a.png"), " "));
        Assert.Throws<ArgumentException>(() => Card.Create().RichText(new TextRun("<b>")));
        Assert.Throws<ArgumentException>(() => Card.Create().Table(["<i>"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => ColumnWidth.Weighted(0));
        Assert.Throws<InvalidOperationException>(() => Card.Create()
            .Table(["A"], [.. Enumerable.Repeat<IReadOnlyList<string>>(["x"], CardParser.MaxElements)]).Build());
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
        var policy = new CardImagePolicy(["images.example.com", "*.trusted.test"], new Uri("https://proxy.test/img?k=1"));
        Assert.Equal(expected, policy.Resolve(new Uri(source))?.AbsoluteUri);
    }

    [Fact]
    public void ImagePolicyBlocksUnlistedHostsEvenWithAProxyAndRejectsBadConfiguration()
    {
        Assert.Null(CardImagePolicy.BlockAll.Resolve(new Uri("https://example.com/pixel.gif")));
        Assert.Null(new CardImagePolicy(["images.example.com"]).Resolve(new Uri("https://tracker.test/pixel.gif")));
        Assert.Equal("https://a.test/", new CardImagePolicy(["a.test"]).Resolve(new Uri("https://a.test/"))!.AbsoluteUri);
        Assert.Null(new CardImagePolicy([], new Uri("https://proxy.test/")).Resolve(new Uri("https://a.test/")));

        Assert.Throws<ArgumentException>(() => new CardImagePolicy(["https://example.com/"]));
        Assert.Throws<ArgumentException>(() => new CardImagePolicy(["*"]));
        Assert.Throws<ArgumentException>(() => new CardImagePolicy([], new Uri("http://proxy.test/")));
    }

    private static string Actions(string actions) => $$"""{"type":"ActionSet","actions":[{{actions}}]}""";

    private static Card Parse(string json) => Assert.IsType<CardParseResult.Success>(CardParser.Parse(json)).Card;

    private static void AssertFailure(CardFailure expected, string json) =>
        Assert.Equal(expected, Assert.IsType<CardParseResult.Failure>(CardParser.Parse(json)).Reason);

    private static string Payload(string body, string version = "1.5", string? fallback = null) =>
        $$"""{ "type":"AdaptiveCard", "version":"{{version}}", "body":[{{body}}], "fallbackText":{{JsonSerializer.Serialize(fallback ?? "")}} }""";
}
