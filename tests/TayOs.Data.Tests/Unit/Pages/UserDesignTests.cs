using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.Data.Tests.Unit.Pages.UserPagesHost;

namespace TayOs.Data.Tests.Unit.Pages;

[Trait("Category", "Unit")]
public sealed class UserDesignTests
{
    private static readonly DesignStyleCatalog Catalog = new([new("first", "First"), new("second", "Second")]);

    [Fact]
    public async Task AnOwnerWithoutASavedStyleGetsTheCatalogDefault()
    {
        // Arrange
        await using var host = Create(catalog: Catalog);
        await using var user = await host.OpenUserAsync();

        // Act
        var style = await user.Design.GetAsync(default);

        // Assert
        Assert.Equal("first", style.Id);
        Assert.Equal(Catalog.Styles, user.Design.Styles);
    }

    [Fact]
    public async Task ASavedStyleThatIsNoLongerOfferedReadsAsTheDefault()
    {
        // Arrange
        var store = new InMemoryDashboardPreferenceStore();
        await using var host = Create(preferences: store, catalog: Catalog);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, SavedDashboardPreferences.None with { DesignStyle = "retired" });

        // Act
        var style = await user.Design.GetAsync(default);

        // Assert
        Assert.Equal("first", style.Id);
    }

    [Fact]
    public async Task ASavedStyleIsReadBackForItsOwnerOnlyAndPublishedAfterTheSave()
    {
        // Arrange
        var store = new InMemoryDashboardPreferenceStore();
        await using var host = Create(preferences: store, catalog: Catalog);
        await using var alice = await host.OpenUserAsync();
        await using var bob = await host.OpenUserAsync();
        string? savedAtNotification = null;
        using var watch = alice.Changes.Watch(IUserDesign.Changed)
            .RegisterChangeCallback(_ => savedAtNotification = store.Saved(alice.Id)?.DesignStyle, null);

        // Act
        await alice.Design.SetAsync("second", default);

        // Assert
        Assert.Equal("second", (await alice.Design.GetAsync(default)).Id);
        Assert.Equal("first", (await bob.Design.GetAsync(default)).Id);
        Assert.Equal("second", savedAtNotification);
        Assert.Equal([(alice.Id, IUserDesign.Changed)], host.Changes.Published);
    }

    [Fact]
    public async Task SavingTheStyleAlreadySavedPublishesNothing()
    {
        // Arrange
        var store = new InMemoryDashboardPreferenceStore();
        await using var host = Create(preferences: store, catalog: Catalog);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, SavedDashboardPreferences.None with { DesignStyle = "second" });

        // Act
        await user.Design.SetAsync("second", default);

        // Assert
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task AnUnknownStyleIsRefusedAndSavesNothing()
    {
        // Arrange
        var store = new InMemoryDashboardPreferenceStore();
        await using var host = Create(preferences: store, catalog: Catalog);
        await using var user = await host.OpenUserAsync();

        // Act
        var error = await Record.ExceptionAsync(() => user.Design.SetAsync("unknown", default));

        // Assert
        Assert.Equal("unknown", Assert.IsType<UnknownDesignStyleException>(error).StyleId);
        Assert.Null(store.Saved(user.Id));
        Assert.Empty(host.Changes.Published);
    }

    [Fact]
    public async Task WithoutACatalogOnlyDisplayPreferencesAreBound()
    {
        // Arrange
        await using var host = Create();

        // Act
        await using var user = await host.OpenUserAsync();

        // Assert
        Assert.Null(user.Features.Get<IUserDesign>());
        Assert.NotNull(user.Features.Get<IUserDisplayPreferences>());
    }

    [Fact]
    public async Task DisplayPreferencesDefaultToTheDefaultThemeAndNoTimeZone()
    {
        // Arrange
        var store = new InMemoryDashboardPreferenceStore();
        await using var host = Create(preferences: store);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, new SavedDashboardPreferences(null, "retired-theme", "Not/AZone"));

        // Act
        var preferences = await user.Features.Get<IUserDisplayPreferences>()!.GetAsync(default);

        // Assert
        Assert.Equal(new DisplayPreferences(DashboardTheme.DefaultId, null), preferences);
    }

    [Fact]
    public async Task SavingAThemeAndTimeZoneKeepsTheSavedStyleAndPublishesEachChange()
    {
        // Arrange
        var store = new InMemoryDashboardPreferenceStore();
        await using var host = Create(preferences: store);
        await using var user = await host.OpenUserAsync();
        store.Seed(user.Id, SavedDashboardPreferences.None with { DesignStyle = "second" });
        var preferences = user.Features.Get<IUserDisplayPreferences>()!;
        await preferences.SetThemeAsync("system", default);

        // Act
        await preferences.SetTimeZoneAsync("Pacific/Auckland", default);

        // Assert
        Assert.Equal(new SavedDashboardPreferences("second", "system", "Pacific/Auckland"), store.Saved(user.Id));
        Assert.Equal("Pacific/Auckland", (await preferences.GetAsync(default)).TimeZone?.Id);
        Assert.Equal([(user.Id, IUserDisplayPreferences.Changed), (user.Id, IUserDisplayPreferences.Changed)], host.Changes.Published);
    }

    [Fact]
    public async Task ClearingAnUnsetTimeZonePublishesNothing()
    {
        // Arrange
        var store = new InMemoryDashboardPreferenceStore();
        await using var host = Create(preferences: store);
        await using var user = await host.OpenUserAsync();

        // Act
        await user.Features.Get<IUserDisplayPreferences>()!.SetTimeZoneAsync(null, default);

        // Assert
        Assert.Null(store.Saved(user.Id));
        Assert.Empty(host.Changes.Published);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnavailableThemeOrTimeZoneIsRefused(bool theme)
    {
        // Arrange
        var store = new InMemoryDashboardPreferenceStore();
        await using var host = Create(preferences: store);
        await using var user = await host.OpenUserAsync();
        var preferences = user.Features.Get<IUserDisplayPreferences>()!;

        // Act
        var error = await Record.ExceptionAsync(() => theme
            ? preferences.SetThemeAsync("neon", default)
            : preferences.SetTimeZoneAsync("Not/AZone", default));

        // Assert
        Assert.IsType<UnknownDisplayPreferenceException>(error);
        Assert.Null(store.Saved(user.Id));
        Assert.Empty(host.Changes.Published);
    }
}
