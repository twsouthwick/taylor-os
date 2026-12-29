using Xunit;

namespace TayOs.Mountains.Tests;

[Trait("Category", "Unit")]
public sealed class SkiResortRulesTests
{
    [Theory]
    [InlineData(null, true, null)]
    [InlineData("  ", true, null)]
    [InlineData(" https://www.stevenspass.com/the-mountain/mountain-conditions ", true,
        "https://www.stevenspass.com/the-mountain/mountain-conditions")]
    [InlineData("http://www.stevenspass.com/", false, null)]
    [InlineData("javascript:alert(1)", false, null)]
    [InlineData("ftp://example.com/conditions", false, null)]
    [InlineData("www.stevenspass.com", false, null)]
    [InlineData("/conditions", false, null)]
    [InlineData("https://user:secret@example.com/", false, null)]
    public void ConditionsLinksMustBeAbsoluteHttpsWithoutCredentials(string? text, bool valid, string? expected)
    {
        Assert.Equal(valid, SkiResortRules.TryParseLink(text, out var link));
        Assert.Equal(expected, link?.AbsoluteUri);
    }

    [Fact]
    public void ConditionsLinksAreLimitedInLength()
    {
        var longest = "https://example.com/" + new string('a', SkiResortRules.MaxLinkLength - "https://example.com/".Length);

        Assert.True(SkiResortRules.TryParseLink(longest, out _));
        Assert.False(SkiResortRules.TryParseLink(longest + "a", out _));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("S", true)]
    [InlineData(" Stevens Pass ", true)]
    public void NamesAreOneToEightyCharactersAfterTrimming(string name, bool valid)
    {
        Assert.Equal(valid, SkiResortRules.IsValidName(name));
        Assert.True(SkiResortRules.IsValidName(new string('n', SkiResortRules.MaxNameLength)));
        Assert.False(SkiResortRules.IsValidName(new string('n', SkiResortRules.MaxNameLength + 1)));
    }

    [Fact]
    public void ANewResortRejectsAnHttpLinkAndOutOfRangeCoordinates()
    {
        var resort = new NewSkiResort("Stevens Pass", 47.71, -121.33, 1241, new("https://www.stevenspass.com/"));

        Assert.True(resort.IsValid);
        Assert.True((resort with { Elevation = null, Link = null }).IsValid);
        Assert.False((resort with { Link = new("http://www.stevenspass.com/") }).IsValid);
        Assert.False((resort with { Latitude = 91 }).IsValid);
        Assert.False((resort with { Longitude = -181 }).IsValid);
        Assert.False((resort with { Name = " " }).IsValid);
    }
}
