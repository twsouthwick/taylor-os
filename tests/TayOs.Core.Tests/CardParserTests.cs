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
    [InlineData("""{"type":"Image","fallback":{"type":"TextBlock","text":"<img src=x>"}}""")]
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
            Payload($$"""{"type":"ColumnSet","columns":[{{elements}}],"fallback":"drop"}"""));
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
        AssertFailure(CardFailure.TooDeep, Payload($$"""{"type":"Image","ignored":{{ignored}},"fallback":"drop"}"""));
    }

    [Theory]
    [InlineData("""{"type":"Image"}""")]
    [InlineData("""{"type":"TextBlock","text":"Hi","requires":{"unknown":"1.0"}}""")]
    public void UnsupportedElementWithoutFallbackFails(string element) =>
        AssertFailure(CardFailure.UnsupportedElement, Payload(element));

    [Fact]
    public void ReplacesDropsAndPropagatesUnsupportedElementsToTheirNearestFallback()
    {
        var card = Parse(Payload("""
            {"type":"Container","items":[{"type":"Image"}],
             "fallback":{"type":"TextBlock","text":"Replacement"}},
            {"type":"Input.Text","fallback":"drop"},
            {"type":"Image","fallback":{"type":"Media","fallback":{"type":"TextBlock","text":"Chain"}}},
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
        var card = Parse(Payload(Text + """,{"type":"Container","items":[{"type":"Image"}]}""",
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
    [InlineData("""{"type":"Image","fallback":false}""", CardFailure.InvalidCard)]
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

    private static string Actions(string actions) => $$"""{"type":"ActionSet","actions":[{{actions}}]}""";

    private static Card Parse(string json) => Assert.IsType<CardParseResult.Success>(CardParser.Parse(json)).Card;

    private static void AssertFailure(CardFailure expected, string json) =>
        Assert.Equal(expected, Assert.IsType<CardParseResult.Failure>(CardParser.Parse(json)).Reason);

    private static string Payload(string body, string version = "1.5", string? fallback = null) =>
        $$"""{ "type":"AdaptiveCard", "version":"{{version}}", "body":[{{body}}], "fallbackText":{{JsonSerializer.Serialize(fallback ?? "")}} }""";
}
