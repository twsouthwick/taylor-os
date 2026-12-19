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
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsSubscriptionUnitTests
{
    [Fact]
    public async Task AnotherOwnersOpmlPreviewIsRejectedBeforeAnyDatabaseAccess()
    {
        var factory = Substitute.For<IDbContextFactory<TayOsDbContext>>();
        var contexts = new OwnerScopedDbContextFactory(factory);
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("Confirming a preview must not fetch feeds."));
        var subscriptions = new NewsSubscriptions(new NewsSubscriptionStore(contexts, TimeProvider.System), fetcher,
            new NewsOpmlListStore(contexts, TimeProvider.System));
        var preview = new NewsImportPreview(Guid.NewGuid(),
            [new(1, "https://feeds.example/feed.xml", "Reading", ImportDisposition.New, "Valid",
                new("https://feeds.example/feed.xml", new("Synthetic feed", null)))]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => subscriptions.ConfirmAsync(Guid.NewGuid(), preview));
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
        context.Services.AddPaneViews();
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));

        var tab = context.Render<NewsTab>(parameters => parameters.Add(p => p.Context, new PaneViewContext([], null, default, default)));

        tab.WaitForAssertion(() => Assert.Contains("Unable to access subscriptions. Try again.", tab.Find("[role=alert]").TextContent));
        Assert.Single(tab.FindAll("button"), button => button.TextContent == "Retry loading subscriptions");
    }

    private sealed class SyntheticDbException() : System.Data.Common.DbException("Synthetic transient failure.");
}
