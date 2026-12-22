using Microsoft.Extensions.Options;
using NSubstitute;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsPublisherCatalogTests
{
    [Fact]
    public void NoPublisherIsSupportedUnlessConfigured()
    {
        Assert.Empty(new NewsPublisherCatalog(Options.Create(new NewsPublishersOptions())).All);
    }

    [Theory]
    [InlineData("Fixture", "https://publisher.example.test", "https://publisher.example.test/sign-in", null)]
    [InlineData("fixture", "http://publisher.example.test", "http://publisher.example.test/sign-in", null)]
    [InlineData("fixture", "https://publisher.example.test/news", "https://publisher.example.test/sign-in", null)]
    [InlineData("fixture", "https://10.0.0.5", "https://10.0.0.5/sign-in", null)]
    [InlineData("fixture", "https://publisher.example.test", "https://elsewhere.example.test/sign-in", null)]
    [InlineData("fixture", "https://publisher.example.test", null, null)]
    [InlineData("fixture", "https://publisher.example.test", null, "http://api.example.test")]
    public void InvalidEntriesAreRejected(string id, string origin, string? signIn, string? api)
    {
        var options = new NewsPublishersOptions
        {
            Publishers = [new() { Id = id, Name = "Fixture", Origin = origin, SignInUrl = signIn, AuthorizedApiUrl = api }]
        };

        Assert.NotNull(NewsPublisherCatalog.Validate(options));
    }

    [Fact]
    public void DuplicateOriginsAreRejectedAndUrlsMapToTheirExactOrigin()
    {
        NewsPublisherOptions Entry(string id) => new()
        {
            Id = id, Name = id, Origin = "https://publisher.example.test", SignInUrl = "https://publisher.example.test/sign-in"
        };
        Assert.NotNull(NewsPublisherCatalog.Validate(new() { Publishers = [Entry("one"), Entry("two")] }));

        var catalog = new NewsPublisherCatalog(Options.Create(new NewsPublishersOptions { Publishers = [Entry("one")] }));
        Assert.Equal("one", catalog.FindForUrl("https://publisher.example.test/story")?.Id);
        Assert.Null(catalog.FindForUrl("http://publisher.example.test/story"));
        Assert.Null(catalog.FindForUrl("https://publisher.example.test:8443/story"));
        Assert.Null(catalog.FindForUrl("https://news.publisher.example.test/story"));
    }

    [Fact]
    public async Task OwnerAddedPublishersAreOwnerScopedAndNeverOverrideConfiguredOnes()
    {
        var entries = Substitute.For<INewsPublisherEntries>();
        entries.ListAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new NewsPublisherEntry("custom-one", "Custom", "https://custom.example.test", "https://custom.example.test/login", []),
            new NewsPublisherEntry("custom-two", "Shadow", "https://publisher.example.test", "https://publisher.example.test/login", []),
            new NewsPublisherEntry("configured", "Shadow id", "https://shadow.example.test", "https://shadow.example.test/login", []),
            new NewsPublisherEntry("custom-bad", "Invalid", "http://plain.example.test", "http://plain.example.test/login", [])
        ]);
        var options = Options.Create(new NewsPublishersOptions
        {
            Publishers = [new() { Id = "configured", Name = "Configured", Origin = "https://publisher.example.test",
                SignInUrl = "https://publisher.example.test/sign-in" }]
        });
        var catalog = new NewsPublisherCatalog(options, entries);
        // Another user's scope reads that user's own, empty, entries.
        var otherEntries = Substitute.For<INewsPublisherEntries>();
        otherEntries.ListAsync(Arg.Any<CancellationToken>()).Returns([]);

        var set = await catalog.ForCurrentUserAsync(default);

        Assert.Equal(["configured", "custom-one"], set.All.Select(publisher => publisher.Id));
        Assert.Equal(("Configured", false), (set.FindForUrl("https://publisher.example.test/story")?.Name, set.Find("configured")!.IsCustom));
        Assert.True(set.FindForUrl("https://custom.example.test/story")?.IsCustom);
        Assert.Null((await new NewsPublisherCatalog(options, otherEntries).ForCurrentUserAsync(default)).FindForUrl("https://custom.example.test/story"));
        Assert.Null(catalog.FindForUrl("https://custom.example.test/story"));
        // Hidden entries are retired, which deletes their session and consent and returns their articles to excerpts.
        await entries.Received(1).RemoveAsync("custom-two", Arg.Any<CancellationToken>());
        await entries.Received(1).RemoveAsync("configured", Arg.Any<CancellationToken>());
        await entries.Received(1).RemoveAsync("custom-bad", Arg.Any<CancellationToken>());
        await entries.DidNotReceive().RemoveAsync("custom-one", Arg.Any<CancellationToken>());
    }

    [Fact]
    public void OwnerAddedPublishersFitTheWorkersSignInOriginLimit()
    {
        string[] Others(int count) => [.. Enumerable.Range(1, count).Select(index => $"https://id{index}.example.test")];
        NewsPublisherInput Input(string[] others) =>
            new("Custom", "https://custom.example.test", "https://custom.example.test/login", [.. others, "https://custom.example.test", others[0]]);

        Assert.Equal(7, NewsPublisherCatalog.ValidateEntry("custom-one", Input(Others(7))).NavigationOrigins.Count);
        var error = Assert.Throws<FormatException>(() => NewsPublisherCatalog.ValidateEntry("custom-one", Input(Others(8))));
        Assert.Contains("up to 7 other sign-in origins", error.Message);
    }
}
