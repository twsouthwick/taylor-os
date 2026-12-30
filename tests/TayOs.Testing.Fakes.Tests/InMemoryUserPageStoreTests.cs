using TayOs.Pages;
using Xunit;

namespace TayOs.Testing.Fakes.Tests;

[Trait("Category", "Unit")]
public sealed class InMemoryUserPageStoreTests
{
    private static readonly SavedPage Page = new("mine", "Mine", "page", "grid", 0, false, null);

    [Fact]
    public async Task AWriteSeesTheStateBeforeItsChangesAndAppliesThemOnlyForItsOwner()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = new TayOsTestHost().Configure(_ => { });
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();

        // Act
        var seenDuringWrite = await store.WriteAsync(alice, async (pages, ct) =>
        {
            pages.SavePage(Page);
            pages.SaveLayout("mine", "{}");
            pages.MarkSeeded();
            return await pages.FindAsync("mine", ct);
        }, default);

        // Assert
        Assert.Null(seenDuringWrite);
        Assert.Equal(new SavedPageEntry(Page, "{}"), await store.ReadAsync(alice, (pages, ct) => pages.FindAsync("mine", ct), default));
        Assert.True(store.IsSeeded(alice.Id));
        Assert.Empty(store.Pages(bob.Id));
    }

    [Fact]
    public async Task AWriteThatThrowsSavesNothing()
    {
        // Arrange
        var store = new InMemoryUserPageStore();
        await using var host = new TayOsTestHost().Configure(_ => { });
        await using var user = await host.OpenUserAsync();

        // Act
        var error = await Record.ExceptionAsync(() => store.WriteAsync<bool>(user, (pages, _) =>
        {
            pages.SavePage(Page);
            throw new InvalidOperationException("Refused.");
        }, default));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Empty(store.Pages(user.Id));
    }
}
