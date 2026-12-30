using TayOs.Pages;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.Data.Tests.Unit.Pages.UserPagesHost;

namespace TayOs.Data.Tests.Unit.Pages;

[Trait("Category", "Unit")]
public sealed class UserPagesTests
{
    [Fact]
    public async Task ACreatedPageIsTrimmedAppendedAndPublishedOnlyToItsOwnerAfterItsLayoutIsSaved()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();
        store.Seed(alice.Id, Page("first", 0));
        string? layoutAtNotification = null;
        using var watch = alice.Changes.Watch(IUserPages.Changed)
            .RegisterChangeCallback(_ => layoutAtNotification = store.Layout(alice.Id, store.Pages(alice.Id)[^1].Id), null);

        // Act
        var page = await alice.Pages.CreateAsync("  My workspace  ", "star", "dashboard", Layout, default);

        // Assert
        Assert.Equal(new CustomPage(page.Id, "My workspace", "star", "dashboard", 1, false, Layout), page);
        Assert.Equal(page, await alice.Pages.GetAsync(page.Id, default));
        Assert.Equal(Layout.ToJson(), layoutAtNotification);
        Assert.Equal([(alice.Id, IUserPages.Changed), (alice.Id, IUserPageLayouts.Changed(page.Id))], host.Changes.Published);
        Assert.Empty(await bob.Pages.ListAsync(default));
    }

    [Theory]
    [InlineData("  ", "page", "grid", "title")]
    [InlineData("Two\nlines", "page", "grid", "title")]
    [InlineData("A page", "<svg>", "grid", "iconId")]
    [InlineData("A page", "page", "grid unexpected-class", "layoutStyleId")]
    public async Task InvalidPageDetailsSaveAndPublishNothing(string title, string iconId, string layoutStyleId, string parameter)
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();

        // Act
        var error = await Record.ExceptionAsync(() => user.Pages.CreateAsync(title, iconId, layoutStyleId, Layout, default));

        // Assert
        Assert.Equal(parameter, Assert.IsType<ArgumentException>(error).ParamName);
        Assert.Empty(store.Pages(user.Id));
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task ATitleLongerThanTheLimitIsRefused()
    {
        // Arrange
        await using var host = Create();
        await using var user = await host.OpenUserAsync();
        var title = new string('a', IUserPages.MaxTitleLength + 1);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>("title", () => user.Pages.CreateAsync(title, "page", "grid", Layout, default));
    }

    [Fact]
    public async Task AnOwnerAtThePageCapCantCreateAnotherPage()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        for (var i = 0; i < IUserPages.MaxPages; i++)
            store.Seed(user.Id, Page($"p{i}", i));

        // Act
        var error = await Record.ExceptionAsync(() => user.Pages.CreateAsync("One more", "page", "grid", Layout, default));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(IUserPages.MaxPages, store.Pages(user.Id).Count);
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task MovingAndHidingAPageRenumbersThePagesAndKeepsItsLayout()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, Page("a", 0));
        store.Seed(user.Id, Page("b", 1));
        store.Seed(user.Id, Page("c", 2));
        store.SeedLayout(user.Id, "a", Layout.ToJson());

        // Act
        await user.Pages.UpdateAsync("a", " Renamed ", "paper", "newspaper", 2, true, default);

        // Assert
        Assert.Collection(await user.Pages.ListAsync(default),
            page => Assert.Equal(("b", 0), (page.Id, page.Order)),
            page => Assert.Equal(("c", 1), (page.Id, page.Order)),
            page => Assert.Equal(new CustomPage("a", "Renamed", "paper", "newspaper", 2, true, Layout), page));
        Assert.Equal([(user.Id, IUserPages.Changed)], host.Changes.Published);
    }

    [Fact]
    public async Task AnUpdateThatChangesNothingPublishesNothing()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        var page = Page("a", 0);
        store.Seed(user.Id, page);

        // Act
        await user.Pages.UpdateAsync("a", page.Title, page.IconId, page.LayoutStyleId, 0, false, default);

        // Assert
        Assert.Equal([page], store.Pages(user.Id));
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task UpdatingAPageToAPositionPastTheEndIsRefused()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, Page("a", 0));

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("order", () => user.Pages.UpdateAsync("a", "A", "page", "grid", 1, false, default));
    }

    [Fact]
    public async Task UpdatingAPageTheOwnerDoesntHaveIsNotFound()
    {
        // Arrange
        await using var host = Create();
        await using var user = await host.OpenUserAsync();

        // Act & Assert
        await Assert.ThrowsAsync<KeyNotFoundException>(() => user.Pages.UpdateAsync("missing", "A", "page", "grid", 0, false, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheLastVisiblePageCantBeHiddenOrDeleted(bool delete)
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, Page("visible", 0));
        store.Seed(user.Id, Page("hidden", 1, isHidden: true));

        // Act
        var error = await Record.ExceptionAsync(() => delete
            ? user.Pages.DeleteAsync("visible", default)
            : user.Pages.UpdateAsync("visible", "Page visible", "page", "grid", 0, true, default));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal([Page("visible", 0), Page("hidden", 1, isHidden: true)], store.Pages(user.Id));
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task DeletingAPageRemovesItsLayoutRenumbersTheRestAndPublishesBothChanges()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, Page("a", 0));
        store.Seed(user.Id, Page("b", 1));
        store.SeedLayout(user.Id, "a", Layout.ToJson());

        // Act
        await user.Pages.DeleteAsync("a", default);

        // Assert
        Assert.Equal([Page("b", 0)], store.Pages(user.Id));
        Assert.Null(store.Layout(user.Id, "a"));
        Assert.Equal([(user.Id, IUserPages.Changed), (user.Id, IUserPageLayouts.Changed("a"))], host.Changes.Published);
    }

    [Fact]
    public async Task DeletingAPageTheOwnerDoesntHaveChangesNothing()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, Page("a", 0));

        // Act
        await user.Pages.DeleteAsync("missing", default);

        // Assert
        Assert.Equal([Page("a", 0)], store.Pages(user.Id));
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task StartersAreCopiedInOnceAheadOfExistingPagesWithoutPublishing()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store, templates: [TodayStarter, Newspaper, Later]);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, Page("mine", 0));

        // Act
        var pages = await user.Pages.ListAsync(default);

        // Assert
        Assert.Equal([
            new CustomPage("today", "Today", "clock", "grid", 0, false, PageLayout.Empty) { TemplateId = "today" },
            new CustomPage("newspaper", "Newspaper", "paper", "newspaper", 1, false, Layout) { TemplateId = "newspaper" },
            new CustomPage("mine", "Page mine", "page", "grid", 2, false, PageLayout.Empty),
        ], pages);
        Assert.True(store.IsSeeded(user.Id));
        Assert.Null(store.Layout(user.Id, "newspaper"));
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task AnOwnerAtThePageCapStillGetsTheStartersWithTheirSavedLayouts()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store, templates: [TodayStarter, Newspaper]);
        await using var user = await host.OpenUserAsync();
        for (var i = 0; i < IUserPages.MaxPages; i++)
            store.Seed(user.Id, Page($"p{i:00}", i));
        var today = new PageLayout([new PageRow([new PageColumn(["today-now-next"])])]);
        store.SeedLayout(user.Id, "today", today.ToJson());

        // Act
        var pages = await user.Pages.ListAsync(default);

        // Assert
        Assert.Equal(IUserPages.MaxPages + 2, pages.Count);
        Assert.Equal(("today", 0, today), (pages[0].Id, pages[0].Order, pages[0].Layout));
        Assert.Equal(("p00", 2), (pages[2].Id, pages[2].Order));
    }

    [Fact]
    public async Task AStarterTheOwnerDeletedIsNotCopiedInAgain()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store, templates: [TodayStarter, Newspaper]);
        var owner = Guid.NewGuid();
        await using (var first = await host.OpenUserAsync(owner))
        {
            await first.Pages.ListAsync(default);
            await first.Pages.DeleteAsync("today", default);
        }
        await using var user = await host.OpenUserAsync(owner);

        // Act
        var pages = await user.Pages.ListAsync(default);

        // Assert
        Assert.Equal(["newspaper"], pages.Select(page => page.Id));
    }

    [Fact]
    public async Task AStarterWhoseIdIsAlreadyAPageIsLeftAlone()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store, templates: [TodayStarter]);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, Page("today", 0));

        // Act
        var pages = await user.Pages.ListAsync(default);

        // Assert
        Assert.Equal([new CustomPage("today", "Page today", "page", "grid", 0, false, PageLayout.Empty)], pages);
    }

    [Fact]
    public async Task ATemplatesFirstPageUsesTheTemplateIdAndFollowsItsLayoutUntilEdited()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store, templates: [Later, Newspaper]);
        await using var user = await host.OpenUserAsync();
        store.MarkSeeded(user.Id);

        // Act
        var page = await user.Pages.CreateFromTemplateAsync("newspaper", "Evening paper", "paper", "focus", default);

        // Assert
        Assert.Equal(new CustomPage("newspaper", "Evening paper", "paper", "focus", 0, false, Layout) { TemplateId = "newspaper" }, page);
        Assert.Null(store.Layout(user.Id, "newspaper"));
        Assert.Equal(page, await user.Pages.GetAsync("newspaper", default));
        Assert.Equal([Later, Newspaper], user.Pages.Templates);
    }

    [Fact]
    public async Task AnotherPageFromTheSameTemplateGetsANewId()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store, templates: [Later]);
        await using var user = await host.OpenUserAsync();
        await user.Pages.CreateFromTemplateAsync("later", "Someday", "page", "grid", default);

        // Act
        var copy = await user.Pages.CreateFromTemplateAsync("later", "Another day", "page", "grid", default);

        // Assert
        Assert.NotEqual("later", copy.Id);
        Assert.Equal(("later", 1), (copy.TemplateId, copy.Order));
    }

    [Fact]
    public async Task AnUnregisteredTemplateIsRefused()
    {
        // Arrange
        await using var host = Create(templates: [Later]);
        await using var user = await host.OpenUserAsync();

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>("templateId", () => user.Pages.CreateFromTemplateAsync("missing", "Nope", "page", "grid", default));
    }

    [Fact]
    public async Task ResettingATemplatePageRestoresItsDetailsAndLayoutButKeepsItsPlaceAndVisibility()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store, templates: [Newspaper]);
        await using var user = await host.OpenUserAsync();
        store.MarkSeeded(user.Id);
        store.Seed(user.Id, Page("first", 0));
        store.Seed(user.Id, new SavedPage("copy", "Renamed", "star", "dashboard", 1, true, "newspaper"));
        store.SeedLayout(user.Id, "copy", PageLayout.Empty.ToJson());

        // Act
        await user.Pages.ResetAsync("copy", default);

        // Assert
        Assert.Equal(new CustomPage("copy", "Newspaper", "paper", "newspaper", 1, true, Layout) { TemplateId = "newspaper" },
            await user.Pages.GetAsync("copy", default));
        Assert.Null(store.Layout(user.Id, "copy"));
        Assert.Equal([(user.Id, IUserPages.Changed), (user.Id, IUserPageLayouts.Changed("copy"))], host.Changes.Published);
    }

    [Fact]
    public async Task ResettingABlankPageIsRefused()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, Page("blank", 0));

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => user.Pages.ResetAsync("blank", default));
    }

    [Fact]
    public async Task ResettingAPageTheOwnerDoesntHaveIsNotFound()
    {
        // Arrange
        await using var host = Create();
        await using var user = await host.OpenUserAsync();

        // Act & Assert
        await Assert.ThrowsAsync<KeyNotFoundException>(() => user.Pages.ResetAsync("gone", default));
    }

    [Fact]
    public async Task APageWithAnUnreadableSavedLayoutShowsItsTemplatesLayout()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = Create(store, templates: [Newspaper]);
        await using var user = await host.OpenUserAsync();
        store.MarkSeeded(user.Id);
        store.Seed(user.Id, Page("newspaper", 0, templateId: "newspaper"));
        store.SeedLayout(user.Id, "newspaper", """{"rows":[{"columns":[{"blocks":["a"],"width":2}]}]}""");

        // Act
        var page = await user.Pages.GetAsync("newspaper", default);

        // Assert
        Assert.Equal(Layout, page?.Layout);
    }
}
