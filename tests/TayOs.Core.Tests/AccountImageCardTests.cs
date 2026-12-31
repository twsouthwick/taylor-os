using TayOs.Cards;
using TayOs.Images;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class AccountImageCardTests
{
    private static readonly AccountImageReference Photo = new("photos", new ImageRef("asset-1", ImageVariant.Preview), "A beach at dusk");

    [Fact]
    public void ASavedCardHoldsOnlySlotsAndResolvesThemWithItsImages()
    {
        // Arrange
        var card = Card.Create().Text("Memories").AccountImage(Photo, ImageSize.Large).Build();

        // Act
        var saved = CardWriter.Save(card);

        // Assert
        Assert.DoesNotContain("photos", saved.Json);
        Assert.DoesNotContain("asset-1", saved.Json);
        Assert.Contains("\"slot\":0", saved.Json);
        var parsed = Assert.IsType<CardParseResult.Success>(CardParser.Parse(saved.Json, saved.Images)).Card;
        var image = Assert.IsType<AccountImage>(parsed.Body[1]);
        Assert.Equal((Photo, "A beach at dusk", ImageSize.Large), (image.Source, image.AltText, image.Size));
    }

    [Fact]
    public void ACardWithoutAccountImagesSavesNoImages()
    {
        // Arrange
        var card = Card.Create().Text("Plain").Build();

        // Act
        var saved = CardWriter.Save(card);

        // Assert
        Assert.Null(saved.Images);
        Assert.Equal(CardWriter.Write(card), saved.Json);
    }

    [Fact]
    public void AModelWrittenSlotShowsOnlyItsAltText()
    {
        // Arrange
        const string json = """
            {"type":"AdaptiveCard","version":"1.5","body":[{"type":"TayOs.AccountImage","slot":0,"altText":"Look"}]}
            """;

        // Act
        var result = CardParser.Parse(json, images: null);

        // Assert
        var image = Assert.IsType<AccountImage>(Assert.IsType<CardParseResult.Success>(result).Card.Body[0]);
        Assert.Null(image.Source);
        Assert.Equal("Look", image.AltText);
    }

    [Fact]
    public void ImagesSavedForOneCardDoNotResolveInAnEditedCard()
    {
        // Arrange
        var saved = CardWriter.Save(Card.Create().AccountImage(Photo).Build());
        var edited = saved.Json.Replace("A beach at dusk", "Something else", StringComparison.Ordinal);

        // Act
        var result = CardParser.Parse(edited, saved.Images);

        // Assert
        var image = Assert.IsType<AccountImage>(Assert.IsType<CardParseResult.Success>(result).Card.Body[0]);
        Assert.Null(image.Source);
    }

    [Fact]
    public void SlotsInsideContainersResolveInOrder()
    {
        // Arrange
        var other = new AccountImageReference("photos", new ImageRef("asset-2"), "A mountain");
        var card = Card.Create().AccountImage(Photo).Container(Card.Create().AccountImage(other)).Build();
        var saved = CardWriter.Save(card);

        // Act
        var parsed = Assert.IsType<CardParseResult.Success>(CardParser.Parse(saved.Json, saved.Images)).Card;

        // Assert
        Assert.Equal(Photo, Assert.IsType<AccountImage>(parsed.Body[0]).Source);
        var nested = Assert.IsType<Container>(parsed.Body[1]).Items[0];
        Assert.Equal(other, Assert.IsType<AccountImage>(nested).Source);
    }

    [Fact]
    public void ACardCannotHoldMoreThanTheImageLimit()
    {
        // Arrange
        var builder = Card.Create();
        for (var i = 0; i <= CardImages.MaxImages; i++)
            builder.AccountImage(new("photos", new ImageRef($"asset-{i}"), "Photo"));
        var card = builder.Build();

        // Act
        var failure = Record.Exception(() => CardWriter.Save(card));

        // Assert
        Assert.IsType<ArgumentException>(failure);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("line\nbreak")]
    public void ImageKeysMustBeNonEmptyAndPrintable(string key)
    {
        // Arrange
        var create = () => new ImageRef(key);

        // Act
        var failure = Record.Exception(create);

        // Assert
        Assert.IsAssignableFrom<ArgumentException>(failure);
    }

    [Theory]
    [InlineData("https://images.example.com/images/v1.1.t.cGhvdG9z.YQ.mac", null)]
    [InlineData("https://images.example.com/images/V12.x", null)]
    [InlineData("https://images.example.com/images/logo.png", "https://images.example.com/images/logo.png")]
    [InlineData("https://images.example.com/images/v1/logo.png", "https://images.example.com/images/v1/logo.png")]
    public void ImagePolicyNeverLoadsAPrivateImageHandle(string source, string? expected)
    {
        // Arrange
        var policy = new CardImagePolicy(["images.example.com"]);

        // Act
        var resolved = policy.Resolve(new Uri(source));

        // Assert
        Assert.Equal(expected, resolved?.AbsoluteUri);
    }
}
