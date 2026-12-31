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
        // Arrange

        // Act
        var parsed = SkiResortRules.TryParseLink(text, out var link);

        // Assert
        Assert.Equal(valid, parsed);
        Assert.Equal(expected, link?.AbsoluteUri);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void ConditionsLinksAreLimitedInLength(int extraCharacters, bool valid)
    {
        // Arrange
        const string prefix = "https://example.com/";
        var text = prefix + new string('a', SkiResortRules.MaxLinkLength - prefix.Length + extraCharacters);

        // Act
        var parsed = SkiResortRules.TryParseLink(text, out _);

        // Assert
        Assert.Equal(valid, parsed);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("S", true)]
    [InlineData(" Stevens Pass ", true)]
    public void NamesAreOneToEightyCharactersAfterTrimming(string name, bool valid)
    {
        // Arrange

        // Act
        var isValid = SkiResortRules.IsValidName(name);

        // Assert
        Assert.Equal(valid, isValid);
    }

    [Theory]
    [InlineData(80, true)]
    [InlineData(81, false)]
    public void NamesHaveAtMostEightyCharactersAfterTrimming(int length, bool valid)
    {
        // Arrange
        var name = $" {new string('n', length)} ";

        // Act
        var isValid = SkiResortRules.IsValidName(name);

        // Assert
        Assert.Equal(valid, isValid);
    }

    [Theory]
    [InlineData("Stevens Pass", 47.71, -121.33, 1241.0, "https://www.stevenspass.com/", true)]
    [InlineData("Stevens Pass", 47.71, -121.33, null, null, true)]
    [InlineData("Stevens Pass", 47.71, -121.33, 1241.0, "http://www.stevenspass.com/", false)]
    [InlineData("Stevens Pass", 91.0, -121.33, 1241.0, "https://www.stevenspass.com/", false)]
    [InlineData("Stevens Pass", 47.71, -181.0, 1241.0, "https://www.stevenspass.com/", false)]
    [InlineData(" ", 47.71, -121.33, 1241.0, "https://www.stevenspass.com/", false)]
    public void ANewResortRequiresAValidNameCoordinatesAndAnyProvidedLink(
        string name, double latitude, double longitude, double? elevation, string? link, bool valid)
    {
        // Arrange
        var resort = new NewSkiResort(name, latitude, longitude, elevation, link is null ? null : new Uri(link));

        // Act
        var isValid = resort.IsValid;

        // Assert
        Assert.Equal(valid, isValid);
    }
}
