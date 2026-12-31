using TayOs.Accounts;
using Xunit;

namespace TayOs.Photos.Tests;

[Trait("Category", "Unit")]
public sealed class UserPhotoLibraryTests
{
    private static PhotoItem Photo(int index) => new($"{index:D8}-0000-4000-8000-000000000000", PhotoKind.Photo);

    private static string AlbumId(int index) => $"{index:D8}-1111-4000-8000-000000000000";

    [Fact]
    public async Task AlbumsAreSortedByNameCappedAndReadOnceWhileCached()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.Albums.AddRange(Enumerable.Range(0, PhotoLibraryLimits.MaxAlbums + 5)
            .Select(i => new PhotoAlbum(AlbumId(i), $"Album {i:D4}", i)));
        host.Server.Albums.Add(new("not an id!", "Bad", 1));
        await owner.Library.ReadAlbumsAsync("immich", default);

        // Act
        var albums = await owner.Library.ReadAlbumsAsync("immich", default);

        // Assert
        Assert.Equal(1, host.Server.AlbumReads);
        Assert.Equal(PhotoLibraryLimits.MaxAlbums, albums.Count);
        Assert.Equal("Album 0000", albums[0].Name);
        Assert.DoesNotContain(albums, album => album.Name == "Bad");
    }

    [Fact]
    public async Task APageAsksForSixtyPhotosAndIsServedFromTheCacheUntilTheAccountReconnects()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.Photos["recent"] = [.. Enumerable.Range(0, 100).Select(Photo)];
        var first = await owner.Library.ReadPageAsync("immich", PhotoCollection.Recent, null, default);
        await owner.Library.ReadPageAsync("immich", PhotoCollection.Recent, null, default);

        // Act
        owner.Reconnect("immich");
        await owner.Library.ReadPageAsync("immich", PhotoCollection.Recent, null, default);

        // Assert
        Assert.Equal((PhotoLibraryLimits.PageSize, "60"), (first.Items.Count, first.NextCursor));
        Assert.Equal([("recent", (string?)null, PhotoLibraryLimits.PageSize), ("recent", null, PhotoLibraryLimits.PageSize)],
            host.Server.PageReads);
    }

    [Fact]
    public async Task AnAlbumPageIsReadThroughItsCursor()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.Photos[AlbumId(1)] = [.. Enumerable.Range(0, 70).Select(Photo)];

        // Act
        var page = await owner.Library.ReadPageAsync("immich", PhotoCollection.Album(AlbumId(1)), "60", default);

        // Assert
        Assert.Equal((10, (string?)null), (page.Items.Count, page.NextCursor));
        Assert.Equal((AlbumId(1), "60"), (host.Server.PageReads.Single().Collection, host.Server.PageReads.Single().Cursor));
    }

    [Fact]
    public async Task AnInvalidCursorIsRefusedWithoutReadingTheServer()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");

        // Act
        var error = await Record.ExceptionAsync(() =>
            owner.Library.ReadPageAsync("immich", PhotoCollection.Recent, "has space", default));

        // Assert
        Assert.Equal(PhotoLibraryFailure.NotFound, Assert.IsType<PhotoLibraryException>(error).Failure);
        Assert.Empty(host.Server.PageReads);
    }

    [Fact]
    public async Task ARevokedGrantIsNotRead()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        owner.RevokePhotos("immich");

        // Act
        var error = await Record.ExceptionAsync(() => owner.Library.ReadAlbumsAsync("immich", default));

        // Assert
        Assert.Equal(PhotoLibraryFailure.NotFound, Assert.IsType<PhotoLibraryException>(error).Failure);
        Assert.Equal(0, host.Server.AlbumReads);
        Assert.Empty(await owner.Library.ReadAccountsAsync(default));
        Assert.Null(await owner.Library.ReadLinksAsync("immich", default));
    }

    [Theory]
    [InlineData(AccountProviderFailure.ReconnectRequired, PhotoLibraryFailure.Reconnect)]
    [InlineData(AccountProviderFailure.Throttled, PhotoLibraryFailure.Throttled)]
    [InlineData(AccountProviderFailure.Transient, PhotoLibraryFailure.Unavailable)]
    public async Task ProviderFailuresKeepOnlyTheirOutcomeAndAreNotCached(AccountProviderFailure failure, PhotoLibraryFailure expected)
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.LibraryFailure = new AccountProviderException(failure);
        await Record.ExceptionAsync(() => owner.Library.ReadAlbumsAsync("immich", default));
        host.Server.LibraryFailure = new AccountProviderException(failure);

        // Act
        var error = await Record.ExceptionAsync(() => owner.Library.ReadAlbumsAsync("immich", default));

        // Assert
        Assert.Equal(expected, Assert.IsType<PhotoLibraryException>(error).Failure);
        Assert.Equal(2, host.Server.AlbumReads);
    }

    [Fact]
    public async Task AnUnreachableServerFailsWithoutItsResponse()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        host.Server.LibraryFailure = new HttpRequestException("private response body");

        // Act
        var error = await Record.ExceptionAsync(() => owner.Library.ReadPageAsync("immich", PhotoCollection.Recent, null, default));

        // Assert
        var failure = Assert.IsType<PhotoLibraryException>(error);
        Assert.Equal(PhotoLibraryFailure.Unavailable, failure.Failure);
        Assert.DoesNotContain("private", failure.Message);
        Assert.Null(failure.InnerException);
    }

    [Fact]
    public async Task ForgettingACollectionReadsItsAlbumsAndFirstPageAgain()
    {
        // Arrange
        await using var host = PhotosTestHost.Create();
        var owner = await host.OpenAsync("immich");
        await owner.Library.ReadAlbumsAsync("immich", default);
        await owner.Library.ReadPageAsync("immich", PhotoCollection.Recent, null, default);

        // Act
        await owner.Library.ForgetAsync("immich", PhotoCollection.Recent, default);
        await owner.Library.ReadAlbumsAsync("immich", default);
        await owner.Library.ReadPageAsync("immich", PhotoCollection.Recent, null, default);

        // Assert
        Assert.Equal(2, host.Server.AlbumReads);
        Assert.Equal(2, host.Server.PageReads.Count);
    }
}
