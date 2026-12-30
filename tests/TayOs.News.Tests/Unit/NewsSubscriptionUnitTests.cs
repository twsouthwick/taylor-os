using System.Security.Claims;
using Bunit;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.News.Tests;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsSubscriptionUnitTests
{
    [Fact]
    public async Task AnotherOwnersOpmlPreviewIsRejectedBeforeAnyFeedIsReadOrSaved()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => throw new InvalidOperationException("Confirming a preview must not fetch feeds."));
        var (user, stores) = await test.OpenAsync();
        var preview = new NewsImportPreview(Guid.NewGuid(),
            [new(1, "https://feeds.example/feed.xml", "Reading", ImportDisposition.New, "Valid",
                new("https://feeds.example/feed.xml", new("Synthetic feed", null)))]);

        // Act
        var error = await Record.ExceptionAsync(() => user.News.Subscriptions.ConfirmAsync(preview));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(0, stores.Feeds.ExistingLookups);
        Assert.Empty(await stores.Feeds.ListFollowedAsync(default));
        Assert.Empty(test.Http.Requests);
    }

    [Fact]
    public async Task AWrappedTransientDatabaseFailureShowsARetryableError()
    {
        // Arrange
        // EF surfaces this shape when a transient provider failure has no retry strategy.
        var failure = new InvalidOperationException("An exception has been raised that is likely due to a transient failure.",
            new SyntheticDbException());
        var feeds = Substitute.For<INewsFeedStore>();
        feeds.ListFollowedAsync(default).ReturnsForAnyArgs([]);
        await using var test = new NewsSourceTestHost(_ => throw new InvalidOperationException("Loading subscriptions must not fetch feeds."),
            configure: tayOs => tayOs.Builder.Services.AddSingleton<Func<ITayOsUser, INewsFeedStore>>(_ => _ => feeds));
        var (user, _) = await test.OpenAsync();
        // The database becomes unavailable after the owner opens.
        feeds.ListAsync(default!, default).ThrowsAsyncForAnyArgs(failure);
        feeds.AnyAsync(default).ThrowsAsyncForAnyArgs(failure);
        feeds.ReadDigestAsync(default!, default).ThrowsAsyncForAnyArgs(failure);
        feeds.ListFollowedAsync(default).ThrowsAsyncForAnyArgs(failure);
        feeds.ExistingAsync(default!, default).ThrowsAsyncForAnyArgs(failure);
        await using var context = new BunitContext();
        context.Services.AddSingleton(Substitute.For<IAgentOrchestratorService>());
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, user.Id.ToString()));
        context.UseNewsUser(user);

        // Act
        var tab = context.Render<NewsSourcesSettingsTab>(parameters => parameters.Add(p => p.Title, "News sources")
            .Add(p => p.Context, new PaneViewContext([], null, default, default)));

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("Unable to access subscriptions. Try again.", tab.Find("[role=alert]").TextContent));
        Assert.Single(tab.FindAll("button"), button => button.TextContent == "Retry loading subscriptions");
    }

    private sealed class SyntheticDbException() : System.Data.Common.DbException("Synthetic transient failure.");
}
