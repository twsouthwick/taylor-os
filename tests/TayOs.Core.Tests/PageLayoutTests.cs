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
        // Arrange
        var layout = Layout([["today-now-next"], [], ["tasks-today", "weather-today"]], [["inbox-digest"]]);
        var reordered = Layout([["today-now-next"], [], ["weather-today", "tasks-today"]], [["inbox-digest"]]);

        // Act
        var success = PageLayout.TryParse(layout.ToJson(), out var parsed);

        // Assert
        Assert.True(success);
        Assert.Equal(layout, parsed);
        Assert.Equal(["today-now-next", "tasks-today", "weather-today", "inbox-digest"], parsed!.BlockIds);
        Assert.NotEqual(layout, reordered);
    }

    [Theory]
    [InlineData("too many columns")]
    [InlineData("empty row")]
    [InlineData("duplicate block")]
    [InlineData("space in block ID")]
    [InlineData("empty block ID")]
    [InlineData("too many rows")]
    [InlineData("too many blocks")]
    public void RejectsLayoutsThatBreakTheRules(string rule)
    {
        // Arrange
        string[][][] rows = rule switch
        {
            "too many columns" => [[["a"], ["b"], ["c"], ["d"]]],
            "empty row" => [[]],
            "duplicate block" => [[["a"]], [["b", "a"]]],
            "space in block ID" => [[["has space"]]],
            "empty block ID" => [[[""]]],
            "too many rows" => Enumerable.Range(0, PageLayout.MaxRows + 1).Select(_ => new[] { Array.Empty<string>() }).ToArray(),
            "too many blocks" => [[Enumerable.Range(0, PageLayout.MaxBlocks + 1).Select(i => $"block-{i}").ToArray()]],
            _ => throw new ArgumentOutOfRangeException(nameof(rule)),
        };

        // Act & Assert
        Assert.Throws<InvalidPageLayoutException>(() => Layout(rows));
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
        // Arrange

        // Act
        var success = PageLayout.TryParse(json, out var layout);

        // Assert
        Assert.False(success);
        Assert.Null(layout);
    }

    [Theory]
    [InlineData("today", true)]
    [InlineData("newspaper-2", true)]
    [InlineData("Today", false)]
    [InlineData("", false)]
    [InlineData("today/paper", false)]
    public void ValidatesPageIds(string pageId, bool valid)
    {
        // Arrange

        // Act
        var actual = PageLayout.IsValidPageId(pageId);

        // Assert
        Assert.Equal(valid, actual);
    }
}
