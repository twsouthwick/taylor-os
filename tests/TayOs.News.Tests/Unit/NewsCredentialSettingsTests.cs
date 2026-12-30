using TayOs.Components.Panes.News;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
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
    public async Task RejectsFeedUrlContainingDecodedPasswordBeforeSaving(string password, string url)
    {
        var settings = new NewsCredentialSettings(null!, () => null!, new NewsFetchCancellation(), TestUsers.Features(Guid.NewGuid()));

        var error = await Assert.ThrowsAsync<FeedInputException>(() => settings.SaveAsync(null,
            NewsCredentialUse.Feed, url, new(NewsCredentialScheme.Basic, "fixture", password), default));

        Assert.Equal("Enter the credential separately, not in the URL.", error.Message);
        Assert.DoesNotContain(url, error.ToString());
    }
}
