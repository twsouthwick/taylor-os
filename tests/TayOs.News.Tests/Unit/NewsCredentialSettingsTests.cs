using TayOs.News.Tests;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsCredentialSettingsTests
{
    [Theory]
    [InlineData("x", "https://feeds.example/feed-x.xml")]
    [InlineData("abc123", "https://feeds.example/feed-abc123.xml")]
    [InlineData("abc123", "https://feeds.example/feed-%61bc123.xml")]
    [InlineData("fixture&grant", "https://feeds.example/feed-fixture%26grant.xml")]
    public async Task AFeedUrlContainingTheDecodedPasswordIsRejectedBeforeSaving(string password, string url)
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, stores) = await test.OpenAsync();

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => user.News.CredentialSettings.SaveAsync(null,
            NewsCredentialUse.Feed, url, new(NewsCredentialScheme.Basic, "fixture", password), default));

        // Assert
        Assert.Equal("Enter the credential separately, not in the URL.", error.Message);
        Assert.DoesNotContain(url, error.ToString());
        Assert.Empty(await user.News.Credentials.ListAsync(default));
        Assert.Empty(await stores.Feeds.ListFollowedAsync(default));
    }
}
