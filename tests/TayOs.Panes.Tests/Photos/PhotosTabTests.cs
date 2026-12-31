using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Layout;
using TayOs.Components.Panes.Photos;
using TayOs.Images;
using TayOs.Photos;
using Xunit;
using static TayOs.Panes.Tests.Photos.PhotosFakes;

namespace TayOs.Panes.Tests.Photos;

[Trait("Category", "Unit")]
public sealed class PhotosTabTests
{
    private readonly Guid _owner = Guid.NewGuid();

    [Fact]
    public void AlbumsAreRailChoicesAfterRecentAndTheRecentLibraryIsTheMainGrid()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home"));
        inputs.Albums["home"] = [new(AlbumId, "Summer", 12), new("8b9c0d1e-2f3a-4b4c-9d5e-6f7a8b9c0d1e", "Single", 1)];
        inputs.Photos["recent"] = [.. Many(5)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var controls = tab.PaneControls();
        Assert.Equal(PaneRegion.CommandActions, controls.Single(control => control.Id == "photos-refresh").Region);
        Assert.DoesNotContain(controls, control => control.Id == "photos-accounts");
        var albums = Model<PhotoChoicesModel>(controls, "photos-albums", PaneRegion.Rail);
        Assert.Equal([("Recent", null, true), ("Summer", "12 photos", false), ("Single", "1 photo", false)],
            albums.Choices.Select(choice => (choice.Title, choice.Detail, choice.Selected)));
        var grid = Model<PhotoGridModel>(controls, "photos-grid", PaneRegion.Main);
        Assert.Equal(("Recent", "home"), (grid.Title, grid.AccountAlias));
        Assert.Equal([("home", "recent", (string?)null)], inputs.PageReads);
    }

    [Fact]
    public async Task SelectingAnAlbumStartsTheGridOverForThatAlbum()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home"));
        inputs.Albums["home"] = [new(AlbumId, "Summer", 2)];
        inputs.Photos["recent"] = [.. Many(5)];
        inputs.Photos[AlbumId] = [.. Many(2)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var recentKey = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main).Key;
        var summer = Model<PhotoChoicesModel>(tab.PaneControls(), "photos-albums", PaneRegion.Rail).Choices[1];

        // Act
        await tab.InvokeAsync(() => summer.Select.InvokeAsync());

        // Assert
        var controls = tab.PaneControls();
        var grid = Model<PhotoGridModel>(controls, "photos-grid", PaneRegion.Main);
        Assert.Equal("Summer", grid.Title);
        Assert.NotEqual(recentKey, grid.Key);
        Assert.Equal(("home", AlbumId, (string?)null), inputs.PageReads[^1]);
        Assert.Equal(["Summer"], Model<PhotoChoicesModel>(controls, "photos-albums", PaneRegion.Rail).Choices
            .Where(choice => choice.Selected).Select(choice => choice.Title));
    }

    [Fact]
    public async Task AnEmptyLibraryAndAnEmptyAlbumSayTheyHaveNoPhotos()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home"));
        inputs.Albums["home"] = [new(AlbumId, "Summer", 0)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var library = State(tab.PaneControls(), "photos-empty");
        var summer = Model<PhotoChoicesModel>(tab.PaneControls(), "photos-albums", PaneRegion.Rail).Choices[1];

        // Act
        await tab.InvokeAsync(() => summer.Select.InvokeAsync());

        // Assert
        Assert.Equal((PaneRegion.Main, PaneStateKind.Empty, "No photos yet."), (library.Region, library.Kind, library.Text));
        Assert.Equal("This album has no photos.", State(tab.PaneControls(), "photos-empty").Text);
        Assert.DoesNotContain(tab.PaneControls(), control => control.Id == "photos-grid");
    }

    [Fact]
    public async Task AnUnavailableServerIsAnErrorThatCanBeRetried()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home")) { PageFailure = PhotoLibraryFailure.Unavailable };
        inputs.Photos["recent"] = [.. Many(3)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var failed = State(tab.PaneControls(), "photos-grid-failed");
        inputs.PageFailure = null;

        // Act
        await tab.InvokeAsync(() => failed.Action!.Click.InvokeAsync());

        // Assert
        Assert.Equal((PaneRegion.Main, PaneStateKind.Error), (failed.Region, failed.Kind));
        Assert.Equal("Photos couldn't be loaded. Photo server couldn't be reached.", failed.Text);
        Assert.Equal("Try again", failed.Action!.Text);
        Assert.Contains(tab.PaneControls(), control => control.Id == "photos-grid");
        Assert.DoesNotContain(tab.PaneControls(), control => control.Id == "photos-grid-failed");
    }

    [Fact]
    public void ARejectedSignInLinksToTheAccountInAccounts()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home")) { PageFailure = PhotoLibraryFailure.Reconnect };
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var failed = State(tab.PaneControls(), "photos-grid-failed");
        Assert.StartsWith("Home photos: The server rejected the saved sign-in.", failed.Text);
        Assert.Equal("Update in Accounts", failed.Action!.Text);
        Assert.Contains("home", failed.Action.Href);
        Assert.True(failed.Action.SameTab);
    }

    [Fact]
    public void AlbumsThatCannotBeLoadedLeaveRecentPhotosAvailable()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home")) { AlbumsFailure = PhotoLibraryFailure.Throttled };
        inputs.Photos["recent"] = [.. Many(3)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var controls = tab.PaneControls();
        var failed = State(controls, "photos-albums-failed");
        Assert.Equal(PaneRegion.Rail, failed.Region);
        Assert.Contains("Photo server asked Taylor OS to slow down", failed.Text);
        Assert.Equal(["Recent"], Model<PhotoChoicesModel>(controls, "photos-albums", PaneRegion.Rail).Choices.Select(c => c.Title));
        Assert.Contains(controls, control => control.Id == "photos-grid");
    }

    [Fact]
    public async Task TheGridReadsFurtherPagesAsRowsAreRequested()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home"));
        inputs.Photos["recent"] = [.. Many(130)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var grid = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main);

        // Act
        var rows = await grid.LoadRows(14, 4, default);

        // Assert
        Assert.Equal([("home", "recent", (string?)null), ("home", "recent", "60")], inputs.PageReads);
        Assert.Equal(4, rows.Rows.Count);
        Assert.Equal(PhotoGridModel.Columns, rows.Rows[0].Count);
        Assert.Equal(Photo(56).Key, rows.Rows[0][0].Key);
        Assert.Equal(30 + 1, rows.TotalRows);
    }

    [Fact]
    public async Task TheGridStopsAtThePhotoLimitAndOffersTheAlbumInTheProvidersApp()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home")) { Endless = true };
        inputs.Albums["home"] = [new(AlbumId, "Everything", 9000)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var album = Model<PhotoChoicesModel>(tab.PaneControls(), "photos-albums", PaneRegion.Rail).Choices[1];
        await tab.InvokeAsync(() => album.Select.InvokeAsync());
        var grid = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main);

        // Act
        var rows = await grid.LoadRows(0, PhotoLibraryLimits.MaxPhotos, default);

        // Assert
        Assert.Equal(PhotoLibraryLimits.MaxPages, inputs.PageReads.Count(read => read.Collection == AlbumId));
        Assert.Equal(PhotoLibraryLimits.MaxPhotos / PhotoGridModel.Columns, rows.TotalRows);
        var limit = State(tab.PaneControls(), "photos-limit");
        Assert.Equal((PaneRegion.Top, PaneStateKind.Notice), (limit.Region, limit.Kind));
        Assert.Equal("Showing the newest 3,000 photos. Open Photo server to see more.", limit.Text);
        Assert.Equal($"https://photos.example.test/albums/{AlbumId}", limit.Action!.Href);
    }

    [Fact]
    public async Task AFailedLaterPageKeepsTheLoadedPhotosAndOffersARetry()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home")) { Endless = true };
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var grid = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main);
        inputs.PageFailure = PhotoLibraryFailure.Unavailable;

        // Act
        var rows = await grid.LoadRows(10, 10, default);

        // Assert
        var failed = State(tab.PaneControls(), "photos-more-failed");
        Assert.Equal(PaneRegion.Top, failed.Region);
        Assert.Equal(5, rows.Rows.Count);
        Assert.Equal(PhotoLibraryLimits.PageSize / PhotoGridModel.Columns, rows.TotalRows);
        Assert.Contains(tab.PaneControls(), control => control.Id == "photos-grid");
    }

    [Fact]
    public async Task TryAgainAfterAFailedLaterPageReadsThatPageAgainInPlace()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home")) { Endless = true };
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var grid = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main);
        inputs.PageFailure = PhotoLibraryFailure.Unavailable;
        await grid.LoadRows(10, 10, default);
        var failed = State(tab.PaneControls(), "photos-more-failed");
        inputs.PageFailure = null;

        // Act
        await tab.InvokeAsync(() => failed.Action!.Click.InvokeAsync());

        // Assert
        Assert.Equal(("home", "recent", "60"), inputs.PageReads[^1]);
        Assert.DoesNotContain(tab.PaneControls(), control => control.Id == "photos-more-failed");
        var retried = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main);
        Assert.Equal(grid.Key, retried.Key);
        Assert.NotEqual(grid.Revision, retried.Revision);
        Assert.Equal(2 * PhotoLibraryLimits.PageSize / PhotoGridModel.Columns + 1, (await retried.LoadRows(0, 1, default)).TotalRows);
    }

    [Fact]
    public async Task PagesWithNothingToShowAreSkippedUntilPhotosAreFound()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home"));
        inputs.ScriptedPages.Enqueue(new([], "hidden-1"));
        inputs.ScriptedPages.Enqueue(new([], "hidden-2"));
        inputs.ScriptedPages.Enqueue(new([Photo(1)], "more"));
        inputs.ScriptedPages.Enqueue(new([], "hidden-3"));
        inputs.ScriptedPages.Enqueue(new([Photo(2)], null));
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var grid = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main);

        // Act
        var rows = await grid.LoadRows(0, 2, default);

        // Assert
        Assert.Equal([null, "hidden-1", "hidden-2", "more", "hidden-3"], inputs.PageReads.Select(read => read.Cursor));
        Assert.Equal([Photo(1).Key, Photo(2).Key], Assert.Single(rows.Rows).Select(item => item.Key));
        Assert.Equal(1, rows.TotalRows);
    }

    [Fact]
    public async Task AnAccountChangeReadsTheSelectedAccountAgainAndKeepsItsAlbum()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home"));
        inputs.Albums["home"] = [new(AlbumId, "Summer", 2)];
        inputs.Photos[AlbumId] = [.. Many(2)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var summer = Model<PhotoChoicesModel>(tab.PaneControls(), "photos-albums", PaneRegion.Rail).Choices[1];
        await tab.InvokeAsync(() => summer.Select.InvokeAsync());
        var grid = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main);
        await tab.InvokeAsync(() => grid.Open(Photo(1)).InvokeAsync());
        inputs.Photos[AlbumId] = [Photo(7)];
        var changes = (FakeOwnerChanges)ui.Services.GetRequiredService<TayOs.Services.IOwnerChanges>();

        // Act
        await tab.InvokeAsync(() => changes.Publish(_owner, TayOs.Models.ChangeTopic.Account("home")));

        // Assert
        tab.WaitForAssertion(() =>
        {
            var reopened = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main);
            Assert.Equal("Summer", reopened.Title);
            Assert.NotEqual(grid.Key, reopened.Key);
            Assert.Equal([Photo(7).Key], reopened.LoadRows(0, 1, default).Result.Rows.Single().Select(item => item.Key));
            Assert.DoesNotContain(tab.PaneControls(), control => control.Id == "photos-preview");
        });
    }

    [Theory]
    [InlineData("https://photos.example.test/", "https://photos.example.test/photos/00000003-0000-4000-8000-000000000000")]
    [InlineData(null, null)]
    public async Task SelectingAPhotoOpensItsPreviewWithALinkOnlyWhenTheServerHasOne(string? server, string? expected)
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home")) { LinkBase = server is null ? null : new Uri(server) };
        inputs.Photos["recent"] = [.. Many(5)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var grid = Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main);

        // Act
        await tab.InvokeAsync(() => grid.Open(Photo(3)).InvokeAsync());

        // Assert
        var preview = Model<PhotoPreviewModel>(tab.PaneControls(), "photos-preview", PaneRegion.Detail);
        Assert.Equal(expected, preview.Link?.AbsoluteUri);
        Assert.Equal(("home", Photo(3).Key, ImageVariant.Preview), (preview.Image.AccountAlias, preview.Image.Image.Key, preview.Image.Image.Variant));
        Assert.Equal(("Photo from July 4, 2025", "Open in Photo server"), (preview.Caption, preview.LinkText));
    }

    [Fact]
    public async Task EachAccountIsAChoiceAndSelectingOneReadsItsRecentPhotos()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home"), Account("cabin", "Cabin photos"));
        inputs.Photos["recent"] = [.. Many(2)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var accounts = Model<PhotoChoicesModel>(tab.PaneControls(), "photos-accounts", PaneRegion.Rail);

        // Act
        await tab.InvokeAsync(() => accounts.Choices[1].Select.InvokeAsync());

        // Assert
        Assert.Equal([("Home photos", "Photo server"), ("Cabin photos", "Photo server")],
            accounts.Choices.Select(choice => (choice.Title, choice.Detail)));
        Assert.Equal(("cabin", "recent", (string?)null), inputs.PageReads[^1]);
        Assert.Equal("cabin", Model<PhotoGridModel>(tab.PaneControls(), "photos-grid", PaneRegion.Main).AccountAlias);
    }

    [Fact]
    public async Task RefreshForgetsTheCollectionAndReadsItAgain()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home"));
        inputs.Photos["recent"] = [.. Many(2)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();
        var tab = Render(ui);
        var refresh = tab.PaneControls().OfType<PaneButtonControl>().Single(control => control.Id == "photos-refresh");

        // Act
        await tab.InvokeAsync(() => refresh.Button.Click.InvokeAsync());

        // Assert
        Assert.Equal([("home", "recent")], inputs.Refreshes);
        Assert.Equal(2, inputs.PageReads.Count);
    }

    [Fact]
    public void WithoutAPhotosAccountThePaneOffersSetupAndNamesAccountsMissingAccess()
    {
        // Arrange
        var inputs = new PhotosInputs { Data = new([], [new("mail", "Work mail", ConnectedAccountAccess.None)]) };
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var notice = Assert.Single(tab.PaneControls());
        Assert.Equal(("photos-access-mail", PaneRegion.Top), (notice.Id, notice.Region));
        Assert.Equal("Work mail doesn't have Photos access.", ((PaneStateControl)notice).Text);
        Assert.Empty(inputs.PageReads);
    }

    [Fact]
    public void WithNoAccountsAtAllThePaneSaysSo()
    {
        // Arrange
        using var ui = CreateContext(_owner, new PhotosInputs());
        ui.StubPaneShell();

        // Act
        var tab = Render(ui);

        // Assert
        var empty = State(tab.PaneControls(), "photos-no-accounts");
        Assert.Equal((PaneRegion.Main, PaneStateKind.Empty), (empty.Region, empty.Kind));
    }

    [Fact]
    public void ClickingAThumbnailOpensItsPreviewWithALinkIntoTheProvidersAppInANewTab()
    {
        // Arrange
        var inputs = new PhotosInputs(Account("home"));
        inputs.Photos["recent"] = [Photo(1, PhotoKind.Video)];
        using var ui = CreateContext(_owner, inputs);
        ui.StubPaneShell("photos-grid", "photos-preview");
        var tab = Render(ui);
        var thumbnail = tab.WaitForElement(".photo-grid__photo");
        var thumbnailImage = thumbnail.QuerySelector("img")!;
        var badge = thumbnail.QuerySelector(".photo-grid__badge")?.TextContent;

        // Act
        thumbnail.Click();

        // Assert
        Assert.Equal(($"/images/home.{Photo(1).Key}.Thumbnail", "Video from July 4, 2025", "Video"),
            (thumbnailImage.GetAttribute("src"), thumbnailImage.GetAttribute("alt"), badge));
        tab.WaitForAssertion(() =>
        {
            var preview = tab.Find("figure.photo-preview");
            Assert.Equal($"/images/home.{Photo(1).Key}.Preview", preview.QuerySelector("img")?.GetAttribute("src"));
            var link = preview.QuerySelector("a")!;
            Assert.Equal($"https://photos.example.test/photos/{Photo(1).Key}", link.GetAttribute("href"));
            Assert.Equal(("_blank", "noopener noreferrer"), (link.GetAttribute("target"), link.GetAttribute("rel")));
            Assert.Equal("Open in Photo server", link.TextContent.Trim());
        });
    }

    private static T Model<T>(IReadOnlyList<PaneControl> controls, string id, PaneRegion region)
    {
        var control = Assert.Single(controls, control => control.Id == id);
        Assert.Equal(region, control.Region);
        return Assert.IsType<T>(control.GetType().GetProperty("Model")!.GetValue(control));
    }

    private static PaneStateControl State(IReadOnlyList<PaneControl> controls, string id) =>
        Assert.IsType<PaneStateControl>(Assert.Single(controls, control => control.Id == id));

    private IRenderedComponent<PhotosTab> Render(BunitContext ui) =>
        ui.Render<PhotosTab>(parameters => parameters
            .Add(component => component.Title, "Photos")
            .Add(component => component.Context, new PaneViewContext([], null, default, default, OwnerId: _owner)));
}
