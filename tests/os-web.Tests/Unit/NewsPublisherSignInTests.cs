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

    [Theory]
    [InlineData("Fixture", "http://custom.example.test", "http://custom.example.test/login", "", "invalid origin")]
    [InlineData("Fixture", "https://custom.example.test/news", "https://custom.example.test/login", "", "invalid origin")]
    [InlineData("Fixture", "https://127.0.0.1", "https://127.0.0.1/login", "", "invalid origin")]
    [InlineData("Fixture", "https://custom.example.test", "https://elsewhere.example.test/login", "", "sign-in URL")]
    [InlineData("Fixture", "https://custom.example.test", "", "", "signing in")]
    [InlineData("Fixture", "https://custom.example.test", "https://custom.example.test/login", "http://id.example.test", "invalid origin")]
    [InlineData(" ", "https://custom.example.test", "https://custom.example.test/login", "", "name")]
    [InlineData("Fixture", Origin, Origin + "/login", "", "already a configured publisher")]
    public async Task AddedPublishersPassTheSameValidationAsConfiguredOnes(string name, string origin, string signIn,
        string navigation, string reason)
    {
        var test = new Harness();

        var error = await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.AddAsync(test.Owner,
            new(name, origin, signIn, navigation.Length == 0 ? [] : [navigation]), default));

        Assert.Contains(reason, error.Message);
        Assert.Empty(test.Entries.Saved);
    }

    [Fact]
    public async Task AddedPublishersAreOwnerScopedEditableAndUseTheSameSignInWindow()
    {
        var test = new Harness();
        await test.SignIn.AddAsync(test.Owner, new(" Custom News ", "https://custom.example.test/",
            "https://custom.example.test/login", ["https://id.custom.example.test", " "]), default);

        var added = Assert.Single(await test.SignIn.ListAsync(test.Owner, default), view => view.IsCustom);
        Assert.Equal(("Custom News", "https://custom.example.test", "https://custom.example.test/login"),
            (added.Name, added.Origin, added.SignInUrl));
        Assert.Equal(["https://id.custom.example.test"], added.NavigationOrigins);
        Assert.DoesNotContain(await test.SignIn.ListAsync(Guid.NewGuid(), default), view => view.IsCustom);
        Assert.All(await test.SignIn.ListAsync(test.Owner, default), view => Assert.Equal(view.Id == added.Id, view.IsCustom));

        NewsBrowserSignInRequest? opened = null;
        test.Browser.StartAsync(Arg.Do<NewsBrowserSignInRequest>(request => opened = request), Arg.Any<CancellationToken>())
            .Returns("attempt-1");
        await test.SignIn.StartAsync(test.Owner, added.Id, default);
        Assert.Equal(["https://custom.example.test", "https://id.custom.example.test"], opened!.NavigationOrigins);
        await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.StartAsync(Guid.NewGuid(), added.Id, default));
        test.Browser.FinishAsync("attempt-1", Arg.Any<CancellationToken>())
            .Returns([new NewsPublisherCookie("session", "synthetic-session-value", "custom.example.test", "/", null, true, true)]);
        test.Sessions.SaveAsync(test.Owner, added.Id, "https://custom.example.test", Arg.Any<IReadOnlyList<NewsPublisherCookie>>(),
            Arg.Any<CancellationToken>(), true).Returns(true);
        await test.SignIn.FinishAsync(test.Owner, added.Id, default);
        await test.Sessions.Received(1).SaveAsync(test.Owner, added.Id, "https://custom.example.test",
            Arg.Any<IReadOnlyList<NewsPublisherCookie>>(), Arg.Any<CancellationToken>(), true);

        await test.SignIn.UpdateAsync(test.Owner, added.Id, new("Renamed News", "https://custom.example.test",
            "https://id.custom.example.test/start", ["https://id.custom.example.test"]), default);
        Assert.Equal(("Renamed News", "https://id.custom.example.test/start"),
            (test.Entries.Saved[(test.Owner, added.Id)].Name, test.Entries.Saved[(test.Owner, added.Id)].SignInUrl));
        await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.UpdateAsync(test.Owner, added.Id,
            new("Renamed News", "https://custom.example.test", "https://other.example.test/start", []), default));
        await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.UpdateAsync(Guid.NewGuid(), added.Id,
            new("Other owner", "https://custom.example.test", "https://custom.example.test/login", []), default));
        Assert.False(await test.SignIn.RemoveAsync(Guid.NewGuid(), added.Id, default));
        Assert.True(test.Entries.Saved.ContainsKey((test.Owner, added.Id)));
    }

    [Fact]
    public async Task ConfiguredPublishersCantBeChangedOrRemoved()
    {
        var test = new Harness();

        await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.UpdateAsync(test.Owner, "fixture-news",
            new("Fixture News", Origin, Origin + "/sign-in", []), default));
        await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.RemoveAsync(test.Owner, "fixture-news", default));

        Assert.Empty(test.Entries.Removed);
        Assert.False(Assert.Single(await test.SignIn.ListAsync(test.Owner, default), view => view.Id == "fixture-news").IsCustom);
    }

    [Fact]
    public async Task RemovingAPublisherClosesItsPendingSignInAndDeletesItsEntry()
    {
        var test = new Harness();
        await test.SignIn.AddAsync(test.Owner, new("Custom News", "https://custom.example.test",
            "https://custom.example.test/login", []), default);
        var id = Assert.Single(test.Entries.Saved).Key.Id;
        test.Browser.StartAsync(Arg.Any<NewsBrowserSignInRequest>(), Arg.Any<CancellationToken>()).Returns("attempt-1");
        await test.SignIn.StartAsync(test.Owner, id, default);

        Assert.True(await test.SignIn.RemoveAsync(test.Owner, id, default));

        await test.Browser.Received(1).CancelAsync("attempt-1", Arg.Any<CancellationToken>());
        Assert.Equal([(test.Owner, id)], test.Entries.Removed);
        Assert.DoesNotContain(await test.SignIn.ListAsync(test.Owner, default), view => view.Id == id);
        await Assert.ThrowsAsync<FeedInputException>(() => test.SignIn.FinishAsync(test.Owner, id, default));
        Assert.False(await test.SignIn.RemoveAsync(test.Owner, id, default));
    }

    private sealed class Harness
    {
        public Guid Owner { get; } = Guid.NewGuid();
        public FakeTimeProvider Time { get; } = new();
        public INewsBrowserWorker Browser { get; } = Substitute.For<INewsBrowserWorker>();
        public INewsPublisherSessionSettings Sessions { get; } = Substitute.For<INewsPublisherSessionSettings>();
        public FakeEntries Entries { get; } = new();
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
            }), Entries);
            SignIn = new NewsPublisherSignIn(catalog, Browser, Sessions, new NewsFetchCancellation(), Time, Entries);
        }
    }

    private sealed class FakeEntries : INewsPublisherEntries
    {
        public Dictionary<(Guid Owner, string Id), NewsPublisherEntry> Saved { get; } = [];
        public List<(Guid Owner, string Id)> Removed { get; } = [];

        public Task<List<NewsPublisherEntry>> ListAsync(Guid owner, CancellationToken ct) =>
            Task.FromResult(Saved.Where(pair => pair.Key.Owner == owner).Select(pair => pair.Value).ToList());

        public Task<NewsPublisherChange> AddAsync(Guid owner, NewsPublisherEntry entry, CancellationToken ct)
        {
            Saved[(owner, entry.Id)] = entry;
            return Task.FromResult(NewsPublisherChange.Saved);
        }

        public Task<NewsPublisherChange> UpdateAsync(Guid owner, NewsPublisherEntry entry, CancellationToken ct)
        {
            if (!Saved.ContainsKey((owner, entry.Id)))
            {
                return Task.FromResult(NewsPublisherChange.Missing);
            }
            Saved[(owner, entry.Id)] = entry;
            return Task.FromResult(NewsPublisherChange.Saved);
        }

        public Task<bool> RemoveAsync(Guid owner, string publisherId, CancellationToken ct)
        {
            if (!Saved.Remove((owner, publisherId)))
            {
                return Task.FromResult(false);
            }
            Removed.Add((owner, publisherId));
            return Task.FromResult(true);
        }
    }
}
