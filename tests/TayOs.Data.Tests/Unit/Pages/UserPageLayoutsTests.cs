using TayOs.Pages;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.Data.Tests.Unit.Pages.UserPagesHost;

namespace TayOs.Data.Tests.Unit.Pages;

[Trait("Category", "Unit")]
public sealed class UserPageLayoutsTests
{
    private static readonly PageLayout Customized = new([
        new PageRow([new PageColumn(["inbox-digest"]), new PageColumn([]), new PageColumn(["tasks-today", "weather-today"])]),
    ]);

    [Fact]
    public async Task ASavedLayoutIsReadBackForItsPageOnlyAndPublishedAfterTheSave()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();
        string? savedAtNotification = null;
        using var watch = alice.Changes.Watch(IUserPageLayouts.Changed("today"))
            .RegisterChangeCallback(_ => savedAtNotification = store.Layout(alice.Id, "today"), null);

        // Act
        await alice.PageLayouts.SaveAsync("today", Customized, default);

        // Assert
        Assert.Equal(Customized, await alice.PageLayouts.GetAsync("today", default));
        Assert.Null(await alice.PageLayouts.GetAsync("newspaper", default));
        Assert.Null(await bob.PageLayouts.GetAsync("today", default));
        Assert.Equal(Customized.ToJson(), savedAtNotification);
        Assert.Equal([(alice.Id, IUserPageLayouts.Changed("today"))], host.Changes.Published);
    }

    [Fact]
    public async Task SavingTheLayoutAlreadySavedPublishesNothing()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.SeedLayout(user.Id, "today", Customized.ToJson());

        // Act
        await user.PageLayouts.SaveAsync("today", Customized, default);

        // Assert
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task SavingACustomPagesLayoutAlsoPublishesThePageChange()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, Page("mine", 0));

        // Act
        await user.PageLayouts.SaveAsync("mine", Customized, default);

        // Assert
        Assert.Equal(Customized, (await user.Pages.GetAsync("mine", default))?.Layout);
        Assert.Equal([(user.Id, IUserPageLayouts.Changed("mine")), (user.Id, IUserPages.Changed)], host.Changes.Published);
    }

    [Fact]
    public async Task ResettingALayoutRemovesItAndPublishesTheChange()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.SeedLayout(user.Id, "today", Customized.ToJson());
        store.SeedLayout(user.Id, "newspaper", Customized.ToJson());

        // Act
        await user.PageLayouts.ResetAsync("today", default);

        // Assert
        Assert.Null(store.Layout(user.Id, "today"));
        Assert.Equal(Customized, await user.PageLayouts.GetAsync("newspaper", default));
        Assert.Equal([(user.Id, IUserPageLayouts.Changed("today"))], host.Changes.Published);
    }

    [Fact]
    public async Task ResettingAPageWithoutASavedLayoutPublishesNothing()
    {
        // Arrange
        await using var host = Create();
        await using var user = await host.OpenUserAsync();

        // Act
        await user.PageLayouts.ResetAsync("today", default);

        // Assert
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task AnUnreadableSavedLayoutReadsAsTheDefault()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        // A layout a later release wrote with a shape this one doesn't understand.
        store.SeedLayout(user.Id, "today", """{"rows":[{"columns":[{"blocks":["a"],"width":2}]}]}""");

        // Act
        var layout = await user.PageLayouts.GetAsync("today", default);

        // Assert
        Assert.Null(layout);
    }

    [Fact]
    public async Task SavingOverAnUnreadableLayoutReplacesIt()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.SeedLayout(user.Id, "today", """{"rows":[{"columns":[{"blocks":["a"],"width":2}]}]}""");

        // Act
        await user.PageLayouts.SaveAsync("today", Customized, default);

        // Assert
        Assert.Equal(Customized, await user.PageLayouts.GetAsync("today", default));
    }

    [Fact]
    public async Task AnInvalidPageIdIsRefused()
    {
        // Arrange
        await using var host = Create();
        await using var user = await host.OpenUserAsync();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>("pageId", () => user.PageLayouts.SaveAsync("Today", Customized, default));
    }
}
