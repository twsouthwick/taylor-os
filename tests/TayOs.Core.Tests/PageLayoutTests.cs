using TayOs.Pages;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class PageLayoutTests
{
    private static PageLayout Layout(params string[][][] rows) =>
        new(rows.Select(row => new PageRow(row.Select(column => new PageColumn(column)))));

    [Fact]
    public void LayoutRoundTripsThroughJsonIncludingEmptyColumns()
    {
        var layout = Layout([["today-now-next"], [], ["tasks-today", "weather-today"]], [["inbox-digest"]]);

        Assert.True(PageLayout.TryParse(layout.ToJson(), out var parsed));
        Assert.Equal(layout, parsed);
        Assert.Equal(["today-now-next", "tasks-today", "weather-today", "inbox-digest"], parsed!.BlockIds);
        Assert.NotEqual(layout, Layout([["today-now-next"], [], ["weather-today", "tasks-today"]], [["inbox-digest"]]));
    }

    [Fact]
    public void RejectsLayoutsThatBreakTheRules()
    {
        Assert.Throws<InvalidPageLayoutException>(() => Layout([["a"], ["b"], ["c"], ["d"]]));
        Assert.Throws<InvalidPageLayoutException>(() => Layout(Array.Empty<string[]>()));
        Assert.Throws<InvalidPageLayoutException>(() => Layout([["a"]], [["b", "a"]]));
        Assert.Throws<InvalidPageLayoutException>(() => Layout([["has space"]]));
        Assert.Throws<InvalidPageLayoutException>(() => Layout([[""]]));
        Assert.Throws<InvalidPageLayoutException>(() =>
            Layout(Enumerable.Range(0, PageLayout.MaxRows + 1).Select(_ => new[] { Array.Empty<string>() }).ToArray()));
        Assert.Throws<InvalidPageLayoutException>(() =>
            Layout([Enumerable.Range(0, PageLayout.MaxBlocks + 1).Select(i => $"block-{i}").ToArray()]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"rows":[{"columns":[]}]}""")]
    [InlineData("""{"rows":[{"columns":[{"blocks":["a","a"]}]}]}""")]
    [InlineData("""{"rows":[{"columns":[{"blocks":[null]}]}]}""")]
    [InlineData("""{"rows":[null]}""")]
    [InlineData("""{"rows":[{"columns":[{"blocks":["a"],"width":2}]}]}""")]
    [InlineData("""{"rows":null}""")]
    public void TryParseRejectsMalformedOrInvalidContent(string json)
    {
        Assert.False(PageLayout.TryParse(json, out var layout));
        Assert.Null(layout);
    }

    [Theory]
    [InlineData("today", true)]
    [InlineData("newspaper-2", true)]
    [InlineData("Today", false)]
    [InlineData("", false)]
    [InlineData("today/paper", false)]
    public void ValidatesPageIds(string pageId, bool valid) => Assert.Equal(valid, PageLayout.IsValidPageId(pageId));
}
