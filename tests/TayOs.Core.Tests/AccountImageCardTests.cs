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
    public void ASavedAccountImageKeepsItsSelectActionLink()
    {
        // Arrange
        var link = CardAction.OpenUrl("Open photo", new Uri("https://photos.example.test/photos/asset-1"));
        var card = Card.Create().AccountImage(Photo, ImageSize.Medium, link).Build();

        // Act
        var saved = CardWriter.Save(card);

        // Assert
        Assert.Contains("\"selectAction\":{\"type\":\"Action.OpenUrl\"", saved.Json);
        var parsed = Assert.IsType<CardParseResult.Success>(CardParser.Parse(saved.Json, saved.Images)).Card;
        var image = Assert.IsType<AccountImage>(Assert.Single(parsed.Body));
        Assert.Equal((Photo, link), (image.Source, image.SelectAction));
    }

    [Fact]
    public void AnAccountImageSelectActionMustBeAnHttpsLink()
    {
        // Arrange
        var link = new OpenUrlAction("Open photo", new Uri("http://photos.local/photos/asset-1"));

        // Act
        var failure = Record.Exception(() => Card.Create().AccountImage(Photo, selectAction: link));

        // Assert
        Assert.IsType<ArgumentException>(failure);
    }

    [Theory]
    [InlineData("""{"type":"Action.Execute","title":"Run","verb":"photos.delete"}""", null)]
    [InlineData("""{"type":"Action.ShowCard","title":"More"}""", null)]
    [InlineData("""{"type":"Action.OpenUrl","title":"Open","url":"https://photos.example.test/p/1"}""", "https://photos.example.test/p/1")]
    public void AParsedSelectActionKeepsOnlyALink(string action, string? expected)
    {
        // Arrange
        var json = $$"""
            {"type":"AdaptiveCard","version":"1.5","body":[{"type":"TayOs.AccountImage","slot":0,"altText":"Look","selectAction":{{action}}}]}
            """;

        // Act
        var result = CardParser.Parse(json);

        // Assert
        var image = Assert.IsType<AccountImage>(Assert.IsType<CardParseResult.Success>(result).Card.Body[0]);
        Assert.Equal(expected, image.SelectAction?.Url.AbsoluteUri);
    }

    [Fact]
    public void AParsedSelectActionWithAnUnsafeUrlRejectsTheCard()
    {
        // Arrange
        const string json = """
            {"type":"AdaptiveCard","version":"1.5","body":[{"type":"TayOs.AccountImage","slot":0,"altText":"Look",
            "selectAction":{"type":"Action.OpenUrl","title":"Open","url":"javascript:alert(1)"}}]}
            """;

        // Act
        var result = CardParser.Parse(json);

        // Assert
        Assert.Equal(CardFailure.UnsafeUrl, Assert.IsType<CardParseResult.Failure>(result).Reason);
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

    [Theory]
    [InlineData("letter case", "https://images.example.com/IMAGES/V1.x")]
    [InlineData("percent-encoded letters", "https://images.example.com/%69mages/%76%31.x")]
    [InlineData("percent-encoded slash", "https://images.example.com/images%2Fv1.x")]
    [InlineData("double percent-encoding", "https://images.example.com/images/%2576%2531.x")]
    [InlineData("dot segments", "https://images.example.com/a/b/../../images/./v1.x")]
    [InlineData("percent-encoded dot segments", "https://images.example.com/a/%2E%2E/images/%2E/v1.x")]
    [InlineData("repeated slashes", "https://images.example.com//images///v1.x")]
    [InlineData("backslashes", "https://images.example.com/images%5Cv1.x")]
    [InlineData("a path base", "https://images.example.com/tayos/images/v2.x")]
    public void ImagePolicyBlocksADisguisedPrivateImageHandle(string form, string source)
    {
        // Arrange
        Assert.NotNull(form);
        var policy = new CardImagePolicy(["images.example.com"]);

        // Act
        var resolved = policy.Resolve(new Uri(source));

        // Assert
        Assert.Null(resolved);
    }

    [Theory]
    [InlineData("/images/v1.x")]
    [InlineData("images/v1.x")]
    [InlineData("../IMAGES/v1.x?size=1")]
    public void ImagePolicyBlocksARelativePrivateImageHandle(string source)
    {
        // Arrange
        var policy = new CardImagePolicy(["images.example.com"]);

        // Act
        var resolved = policy.Resolve(new Uri(source, UriKind.Relative));

        // Assert
        Assert.Null(resolved);
    }
}
