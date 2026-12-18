using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes.News;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsPublisherSignInTests
{
    private const string Origin = "https://publisher.example.test";

    [Fact]
    public async Task StartingOpensTheSupportedPublishersSignInWindowAndMarksItPending()
    {
        var test = new Harness();
        NewsBrowserSignInRequest? opened = null;
        test.Browser.StartAsync(Arg.Do<NewsBrowserSignInRequest>(request => opened = request), Arg.Any<CancellationToken>())
            .Returns("attempt-1");

        await test.SignIn.StartAsync(test.Owner, "fixture-news", default);

        Assert.NotNull(opened);
        Assert.Equal(Origin + "/sign-in", opened.SignInUrl);
        Assert.Equal([Origin, "https://id.example.test"], opened.NavigationOrigins);
        Assert.Equal("publisher.example.test", opened.CookieHost);
        var view = Assert.Single(await test.SignIn.ListAsync(test.Owner, default), publisher => publisher.Id == "fixture-news");
        Assert.True(view.SignInPending);
        Assert.False(Assert.Single(await test.SignIn.ListAsync(Guid.NewGuid(), default), publisher => publisher.Id == "fixture-news").SignInPending);
    }

    [Theory]
    [InlineData("unlisted")]
    [InlineData("api-news")]
    public async Task UnsupportedAndApiPublishersNeverOpenABrowser(string publisher)
    {
        var test = new Harness();

        await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.StartAsync(test.Owner, publisher, default));

        await test.Browser.DidNotReceiveWithAnyArgs().StartAsync(default!, default);
        var api = Assert.Single(await test.SignIn.ListAsync(test.Owner, default), view => view.Id == "api-news");
        Assert.False(api.SignInAvailable);
        Assert.Equal("https://api.example.test/docs", api.AuthorizedApiUrl);
    }

    [Fact]
    public async Task AnotherOwnerCannotFinishTheWindow()
    {
        var test = new Harness();
        test.Browser.StartAsync(Arg.Any<NewsBrowserSignInRequest>(), Arg.Any<CancellationToken>()).Returns("attempt-1");
        await test.SignIn.StartAsync(test.Owner, "fixture-news", default);

        var error = await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.FinishAsync(Guid.NewGuid(), "fixture-news", default));

        Assert.Equal(NewsPublisherSignIn.Expired, error.Message);
        await test.Browser.DidNotReceiveWithAnyArgs().FinishAsync(default!, default);
        Assert.True(Assert.Single(await test.SignIn.ListAsync(test.Owner, default), view => view.Id == "fixture-news").SignInPending);
    }

    [Fact]
    public async Task AnExpiredAttemptClosesTheWindowWithoutSaving()
    {
        var test = new Harness();
        test.Browser.StartAsync(Arg.Any<NewsBrowserSignInRequest>(), Arg.Any<CancellationToken>()).Returns("attempt-1");
        await test.SignIn.StartAsync(test.Owner, "fixture-news", default);
        test.Time.Advance(NewsPublisherSignIn.AttemptLifetime);

        await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.FinishAsync(test.Owner, "fixture-news", default));

        await test.Browser.Received(1).CancelAsync("attempt-1", Arg.Any<CancellationToken>());
        await test.Browser.DidNotReceiveWithAnyArgs().FinishAsync(default!, default);
        await test.Sessions.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default!, default!, default);
    }

    [Fact]
    public async Task FinishingSavesOnlyUnexpiredCookiesForThePublisherHost()
    {
        var test = new Harness();
        test.Browser.StartAsync(Arg.Any<NewsBrowserSignInRequest>(), Arg.Any<CancellationToken>()).Returns("attempt-1");
        var now = test.Time.GetUtcNow();
        test.Browser.FinishAsync("attempt-1", Arg.Any<CancellationToken>()).Returns(
        [
            new("session", "synthetic-session-value", "publisher.example.test", "/", now.AddDays(1), true, true),
            new("shared", "synthetic-shared-value", ".example.test", "/", null, true, false),
            new("identity", "synthetic-identity-value", "id.example.test", "/", null, true, true),
            new("stale", "synthetic-stale-value", "publisher.example.test", "/", now.AddSeconds(-1), true, true)
        ]);
        IReadOnlyList<NewsPublisherCookie>? saved = null;
        test.Sessions.SaveAsync(test.Owner, "fixture-news", Origin, Arg.Do<IReadOnlyList<NewsPublisherCookie>>(cookies => saved = cookies),
            Arg.Any<CancellationToken>()).Returns(true);
        await test.SignIn.StartAsync(test.Owner, "fixture-news", default);

        await test.SignIn.FinishAsync(test.Owner, "fixture-news", default);

        Assert.Equal(["session", "shared"], saved?.Select(cookie => cookie.Name));
        Assert.False(Assert.Single(await test.SignIn.ListAsync(test.Owner, default), view => view.Id == "fixture-news").SignInPending);
    }

    [Fact]
    public async Task FinishingWithoutASessionSavesNothing()
    {
        var test = new Harness();
        test.Browser.StartAsync(Arg.Any<NewsBrowserSignInRequest>(), Arg.Any<CancellationToken>()).Returns("attempt-1");
        test.Browser.FinishAsync("attempt-1", Arg.Any<CancellationToken>())
            .Returns([new NewsPublisherCookie("identity", "synthetic-identity-value", "id.example.test", "/", null, true, true)]);
        await test.SignIn.StartAsync(test.Owner, "fixture-news", default);

        var error = await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.FinishAsync(test.Owner, "fixture-news", default));

        Assert.StartsWith("No signed-in session for Fixture News was found.", error.Message);
        await test.Sessions.DidNotReceiveWithAnyArgs().SaveAsync(default, default!, default!, default!, default);
    }

    private sealed class Harness
    {
        public Guid Owner { get; } = Guid.NewGuid();
        public FakeTimeProvider Time { get; } = new();
        public INewsBrowserWorker Browser { get; } = Substitute.For<INewsBrowserWorker>();
        public INewsPublisherSessionSettings Sessions { get; } = Substitute.For<INewsPublisherSessionSettings>();
        public NewsPublisherSignIn SignIn { get; }

        public Harness()
        {
            Browser.IsAvailable.Returns(true);
            Sessions.ListAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new List<NewsPublisherSessionView>());
            var catalog = new NewsPublisherCatalog(Options.Create(new NewsPublishersOptions
            {
                Publishers =
                [
                    new() { Id = "fixture-news", Name = "Fixture News", Origin = Origin, SignInUrl = Origin + "/sign-in",
                        NavigationOrigins = ["https://id.example.test"] },
                    new() { Id = "api-news", Name = "API News", Origin = "https://api-news.example.test",
                        AuthorizedApiUrl = "https://api.example.test/docs" }
                ]
            }));
            SignIn = new NewsPublisherSignIn(catalog, Browser, Sessions, new NewsFetchCancellation(), Time);
        }
    }
}
