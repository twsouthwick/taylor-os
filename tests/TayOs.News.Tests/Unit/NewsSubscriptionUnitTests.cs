using System.Security.Claims;
using Bunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Data;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsSubscriptionUnitTests
{
    [Fact]
    public async Task AnotherOwnersOpmlPreviewIsRejectedBeforeAnyDatabaseAccess()
    {
        var factory = Substitute.For<IDbContextFactory<TayOsDbContext>>();
        var contexts = new OwnerContexts(factory);
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("Confirming a preview must not fetch feeds."));
        var user = Guid.NewGuid();
        using var services = TestFeedSources.Services();
        var subscriptions = new NewsSubscriptions(new NewsSubscriptionStore(contexts.For(user)),
            TestFeedSources.Binder(user, fetcher, services),
            new NewsOpmlListStore(contexts.For(user), TimeProvider.System), TestUsers.User(user));
        var preview = new NewsImportPreview(Guid.NewGuid(),
            [new(1, "https://feeds.example/feed.xml", "Reading", ImportDisposition.New, "Valid",
                new("https://feeds.example/feed.xml", new("Synthetic feed", null)))]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => subscriptions.ConfirmAsync(preview));
        Assert.Empty(factory.ReceivedCalls());
    }

    [Fact]
    public async Task WrappedTransientDatabaseFailureShowsARetryableError()
    {
        await using var context = new BunitContext();
        var factory = Substitute.For<IDbContextFactory<TayOsDbContext>>();
        // EF surfaces this shape when a transient provider failure has no retry strategy.
        factory.CreateDbContextAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException(
            "An exception has been raised that is likely due to a transient failure.", new SyntheticDbException()));
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("Loading subscriptions must not fetch feeds."));
        NewsRefreshTests.AddQueueServices(context.Services, factory);
        context.Services.AddSingleton(fetcher);
        context.Services.AddNewsPane();
        context.Services.AddSingleton<INewsDigestRuns, UnexpectedNewsDigestStart>();
        var owner = Guid.NewGuid();
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        context.BindCurrentUser(owner);

        var tab = context.Render<NewsSourcesSettingsTab>(parameters => parameters.Add(p => p.Title, "News sources")
            .Add(p => p.Context, new PaneViewContext([], null, default, default)));

        tab.WaitForAssertion(() => Assert.Contains("Unable to access subscriptions. Try again.", tab.Find("[role=alert]").TextContent));
        Assert.Single(tab.FindAll("button"), button => button.TextContent == "Retry loading subscriptions");
    }

    private sealed class SyntheticDbException() : System.Data.Common.DbException("Synthetic transient failure.");
}
