using System.Net;
using Microsoft.Extensions.Options;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.News.Tests.NewsSourceTestHost;

namespace TayOs.News.Tests;

/// <summary>Configured and owner-added publishers, as News's settings list them and its refreshes use them.</summary>
[Trait("Category", "Unit")]
public sealed class NewsPublisherCatalogTests
{
    private const string Publisher = "https://publisher.example.test";
    private const string PublisherExcerptReason = "Taylor OS doesn't sign in to this publisher, so News shows the feed excerpt.";

    [Fact]
    public async Task NoPublisherIsListedUnlessOneIsConfigured()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        var (user, _) = await test.OpenAsync();

        // Act
        var publishers = await user.News.Publishers.ListAsync(default);

        // Assert
        Assert.Empty(publishers);
    }

    [Theory]
    [InlineData("Fixture", "https://publisher.example.test", "https://publisher.example.test/sign-in", null)]
    [InlineData("fixture", "http://publisher.example.test", "http://publisher.example.test/sign-in", null)]
    [InlineData("fixture", "https://publisher.example.test/news", "https://publisher.example.test/sign-in", null)]
    [InlineData("fixture", "https://10.0.0.5", "https://10.0.0.5/sign-in", null)]
    [InlineData("fixture", "https://publisher.example.test", "https://elsewhere.example.test/sign-in", null)]
    [InlineData("fixture", "https://publisher.example.test", null, null)]
    [InlineData("fixture", "https://publisher.example.test", null, "http://api.example.test")]
    public async Task AnInvalidConfiguredPublisherFailsStartup(string id, string origin, string? signIn, string? api)
    {
        // Arrange
        await using var test = new NewsSourceTestHost(configure: tayOs => Configure(tayOs, (id, origin, signIn, api)));

        // Act
        var error = await Record.ExceptionAsync(() => test.Host.Services.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(default));

        // Assert
        Assert.Contains("News:Publishers contains an invalid entry", Assert.IsType<OptionsValidationException>(error).Message);
    }

    [Fact]
    public async Task ConfiguredPublishersWithTheSameOriginFailStartup()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(configure: tayOs => Configure(tayOs,
            ("one", Publisher, Publisher + "/sign-in", null), ("two", Publisher, Publisher + "/sign-in", null)));

        // Act
        var error = await Record.ExceptionAsync(() => test.Host.Services.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(default));

        // Assert
        Assert.IsType<OptionsValidationException>(error);
    }

    [Fact]
    public async Task AConfiguredPublisherCoversOnlyArticlesOnItsExactOrigin()
    {
        // Arrange
        string[] others = ["http://publisher.example.test/story", "https://publisher.example.test:8443/story", "https://news.publisher.example.test/story"];
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri == FeedUrl
            ? Rss(Feed([Publisher + "/story", .. others]))
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<article><p>A synthetic article about a coastal survey. The researchers compared this season's observations with a survey covering the five previous seasons.</p></article>",
                    System.Text.Encoding.UTF8, "text/html")
            }, configure: tayOs => Configure(tayOs, ("one", Publisher, Publisher + "/sign-in", null)));
        var id = Guid.Empty;
        var (user, stores) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));

        // Act
        await test.RefreshAsync(user, id);

        // Assert
        var save = Assert.Single(stores.Refresh.Saves).Save;
        Assert.Equal(PublisherExcerptReason, save.Articles![Assert.Single(save.Items!, item => item.Title == "Story 0").Key].Reason);
        Assert.Equal(others.Order(), test.Http.Requests.Select(request => request.RequestUri!.AbsoluteUri)
            .Where(url => url != FeedUrl && !url.EndsWith("/robots.txt", StringComparison.Ordinal)).Order());
    }

    [Fact]
    public async Task AnOwnersAddedPublishersAreTheirOwnAndNeverOverrideConfiguredOnes()
    {
        // Arrange
        var entries = new Dictionary<Guid, InMemoryNewsPublisherEntries>();
        await using var test = new NewsSourceTestHost(configure: tayOs =>
        {
            Configure(tayOs, ("configured", Publisher, Publisher + "/sign-in", null), names: "Configured");
            tayOs.Builder.Services.AddSingleton<Func<ITayOsUser, INewsPublisherEntries>>(_ => user => entries[user.Id]);
        });
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        (entries[alice], entries[bob]) = (new(), new());
        foreach (var entry in new NewsPublisherEntry[]
        {
            new("custom-one", "Custom", "https://custom.example.test", "https://custom.example.test/login", []),
            new("custom-two", "Shadow", Publisher, Publisher + "/login", []),
            new("configured", "Shadow id", "https://shadow.example.test", "https://shadow.example.test/login", []),
            new("custom-bad", "Invalid", "http://plain.example.test", "http://plain.example.test/login", [])
        })
        {
            await entries[alice].AddAsync(entry, default);
        }
        var (aliceUser, _) = await test.OpenAsync(id: alice);
        var (bobUser, _) = await test.OpenAsync(id: bob);

        // Act
        var aliceList = await aliceUser.News.Publishers.ListAsync(default);
        var bobList = await bobUser.News.Publishers.ListAsync(default);

        // Assert
        Assert.Equal([("configured", "Configured", false), ("custom-one", "Custom", true)],
            aliceList.Select(publisher => (publisher.Id, publisher.Name, publisher.IsCustom)));
        Assert.Equal(["configured"], bobList.Select(publisher => publisher.Id));
        // Hidden entries are retired, which deletes their session and consent and returns their articles to excerpts.
        Assert.Equal(["custom-one"], (await entries[alice].ListAsync(default)).Select(entry => entry.Id));
    }

    [Fact]
    public async Task AnOwnerAddedPublisherFitsTheWorkersSignInOriginLimit()
    {
        // Arrange
        string[] Others(int count) => [.. Enumerable.Range(1, count).Select(index => $"https://id{index}.example.test")];
        NewsPublisherInput Input(string[] others) =>
            new("Custom", "https://custom.example.test", "https://custom.example.test/login", [.. others, "https://custom.example.test", others[0]]);
        await using var test = new NewsSourceTestHost();
        var (user, _) = await test.OpenAsync();

        // Act
        await user.News.Publishers.AddAsync(Input(Others(7)), default);
        var error = await Record.ExceptionAsync(() => user.News.Publishers.AddAsync(Input(Others(8)), default));

        // Assert
        Assert.Equal(7, Assert.Single(await user.News.Publishers.ListAsync(default)).NavigationOrigins.Count);
        Assert.Contains("up to 7 other sign-in origins", Assert.IsType<FeedInputException>(error).Message);
    }

    private static void Configure(ITayOsBuilder tayOs, params (string Id, string Origin, string? SignIn, string? Api)[] publishers) =>
        Configure(tayOs, publishers, null);

    private static void Configure(ITayOsBuilder tayOs, (string Id, string Origin, string? SignIn, string? Api) publisher, string names) =>
        Configure(tayOs, [publisher], names);

    private static void Configure(ITayOsBuilder tayOs, (string Id, string Origin, string? SignIn, string? Api)[] publishers, string? name)
    {
        var configuration = tayOs.Builder.Configuration;
        for (var index = 0; index < publishers.Length; index++)
        {
            var (id, origin, signIn, api) = publishers[index];
            configuration[$"News:Publishers:{index}:Id"] = id;
            configuration[$"News:Publishers:{index}:Name"] = name ?? id;
            configuration[$"News:Publishers:{index}:Origin"] = origin;
            if (signIn is not null)
                configuration[$"News:Publishers:{index}:SignInUrl"] = signIn;
            if (api is not null)
                configuration[$"News:Publishers:{index}:AuthorizedApiUrl"] = api;
        }
    }

    private static string Feed(string[] links) => $"""
        <rss version="2.0"><channel><title>Synthetic feed</title><link>https://publisher.example/</link><description>Sample</description>
        {string.Concat(links.Select((link, index) => $"<item><guid>{index}</guid><title>Story {index}</title><link>{link}</link><description>Feed excerpt</description></item>"))}
        </channel></rss>
        """;
}
