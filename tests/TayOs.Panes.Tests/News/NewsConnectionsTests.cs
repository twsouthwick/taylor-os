using Microsoft.AspNetCore.Http.Features;
using NSubstitute;
using TayOs.Components.Panes.News;
using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Panes.Tests.News;

[Trait("Category", "Unit")]
public sealed class NewsConnectionsTests
{
    [Fact]
    public async Task MatchesSettingsAttentionToFollowedFeedKeys()
    {
        var subscriptions = Substitute.For<INewsSubscriptionStore>();
        var owner = Guid.NewGuid();
        var user = new TestCurrentUser(owner, new FakeOwnerChanges(owner));
        var news = Substitute.For<IUserNews>();
        news.Subscriptions.Returns(subscriptions);
        user.Features.Set(news);
        NewsSubscriptionView AddFeed(string name, bool signIn = false)
        {
            var id = Guid.NewGuid();
            var source = Substitute.For<IFeedSource>();
            source.Id.Returns(id);
            source.Kind.Returns(FeedSourceKind.Feed);
            source.Title.Returns(name);
            source.Url.Returns(new Uri("https://feeds.example.org/rss"));
            user.Features.SetKeyed(id.ToString("D"), source);
            return new(id, source.Url.AbsoluteUri, "Old store title", null, null, false, null, null, 0, signIn);
        }

        var privateFeed = AddFeed("Private feed", signIn: true);
        var pausedListFeed = AddFeed("From a list") with { ListResumeRequired = true };
        var publicFeed = AddFeed("Public feed");
        subscriptions.ListAsync(CancellationToken.None).Returns([privateFeed, pausedListFeed, publicFeed]);

        var rows = (await new NewsConnections().ReadAsync(user, new([], null, default, default), CancellationToken.None))
            .Rows.ToDictionary(row => row.Id);

        Assert.Equal("Private feed", rows[privateFeed.Id.ToString("D")].Title);
        Assert.Equal("feeds.example.org", rows[privateFeed.Id.ToString("D")].Subtitle);
        Assert.Equal("Sign-in required", rows[privateFeed.Id.ToString("D")].Attention?.Label);
        Assert.Equal("List paused", rows[pausedListFeed.Id.ToString("D")].Attention?.Label);
        Assert.Null(rows[publicFeed.Id.ToString("D")].Attention);
    }
}
