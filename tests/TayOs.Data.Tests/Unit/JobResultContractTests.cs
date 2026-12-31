using System.Text.Json;
using TayOs.Cards;
using TayOs.Models;
using TayOs.Services;
using TayOs.Images;
using Xunit;

namespace TayOs.Data.Tests;

[Trait("Category", "Unit")]
public sealed class JobResultContractTests
{
    private const string SavedResult =
        """
        {"Summaries":[{"Id":"s1","Title":"Inbox","Value":"3 read","Description":"Synthetic","Source":"mail"}],"Recommendations":[{"Id":"r1","Title":"Archive","Description":"Synthetic recommendation","Priority":2,"Source":"mail"}],"SuccessfulSteps":1,"FailedSteps":0}
        """;

    [Fact]
    public void PersistedJobResultJsonShapeIsUnchanged()
    {
        // Arrange
        var result = new JobResult(
            [new TabSummary("s1", "Inbox", "3 read", "Synthetic", "mail")],
            [new RecommendationItem("r1", "Archive", "Synthetic recommendation", 2, "mail")],
            1, 0);

        // Act
        var json = JsonSerializer.Serialize(result);

        // Assert
        Assert.Equal(SavedResult, json);
    }

    [Fact]
    public void PersistedJobResultJsonRestoresItsSummary()
    {
        // Arrange
        var expected = new TabSummary("s1", "Inbox", "3 read", "Synthetic", "mail");

        // Act
        var result = JsonSerializer.Deserialize<JobResult>(SavedResult);

        // Assert
        Assert.Equal(expected, Assert.Single(Assert.IsType<JobResult>(result).Summaries));
    }

    [Fact]
    public void ResultsSavedBeforeCardsLoadWithoutCards()
    {
        // Arrange
        const string saved =
            """
            {"Summaries":[{"Id":"s1","Title":"Inbox","Value":"3 read","Description":null,"Source":"mail"}],"Recommendations":[{"Id":"r1","Title":"Archive","Description":"Old","Priority":2,"Source":"mail"}],"SuccessfulSteps":1,"FailedSteps":0}
            """;

        // Act
        var result = JsonSerializer.Deserialize<JobResult>(saved)!;

        // Assert
        Assert.Null(result.CardJson);
        Assert.Null(result.Sections);
        Assert.Equal(new RecommendationItem("r1", "Archive", "Old", 2, "mail"), Assert.Single(result.Recommendations));
    }

    [Fact]
    public void CardsRoundTripWithTheResultAndItsRecommendations()
    {
        // Arrange
        var card = Card.Create().Text("Archive", heading: true).Facts(new Fact("Messages", "5")).Build();
        var result = new JobResult([], [new RecommendationItem("r1", "Archive", "5 newsletters").WithCard(card)], 1, 0).WithCard(card);
        var saved = JsonSerializer.Serialize(result);

        // Act
        var loaded = JsonSerializer.Deserialize<JobResult>(saved)!;

        // Assert
        Assert.Equal(CardWriter.Write(card), loaded.CardJson);
        Assert.Equal(result.Recommendations, loaded.Recommendations);
        Assert.Null(loaded.Sections);
        Assert.IsType<CardParseResult.Success>(CardParser.Parse(loaded.Recommendations[0].CardJson!));
    }

    [Fact]
    public void AccountImagesRoundTripWithTheCardTheyWereSavedFor()
    {
        // Arrange
        var photo = new AccountImageReference("photos", new ImageRef("asset-1", ImageVariant.Preview, "AAEC"), "A beach");
        var card = Card.Create().AccountImage(photo).Build();
        var result = new JobResult([], [new RecommendationItem("r1", "Look", "A memory").WithCard(card)], 1, 0).WithCard(card);
        var saved = JsonSerializer.Serialize(result);

        // Act
        var loaded = JsonSerializer.Deserialize<JobResult>(saved)!;

        // Assert
        Assert.DoesNotContain("photos", loaded.CardJson);
        var parsed = Assert.IsType<CardParseResult.Success>(CardParser.Parse(loaded.CardJson!, loaded.CardImages)).Card;
        Assert.Equal(photo, Assert.IsType<AccountImage>(Assert.Single(parsed.Body)).Source);
        var recommendation = Assert.Single(loaded.Recommendations);
        var recommended = Assert.IsType<CardParseResult.Success>(CardParser.Parse(recommendation.CardJson!, recommendation.CardImages)).Card;
        Assert.Equal(photo, Assert.IsType<AccountImage>(Assert.Single(recommended.Body)).Source);
    }
}
