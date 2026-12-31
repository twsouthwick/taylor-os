using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Photos;
using TayOs.Images;
using TayOs.Photos;
using TayOs.Services;

namespace TayOs.Panes.Tests.Photos;

internal static class PhotosFakes
{
    public static BunitContext CreateContext(Guid owner, PhotosInputs inputs)
    {
        var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var changes = new FakeOwnerChanges(owner);
        ui.Services.AddLogging()
            .AddSingleton(changes)
            .AddSingleton<IOwnerChanges>(changes)
            .AddSingleton<IPhotosPaneInputs>(inputs)
            .AddSingleton<IAccountImageLinks>(new FakeImageLinks())
            .AddSingleton<IErrorBoundaryLogger, FailOnControlError>()
            .AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton(new PaneRoutes([new PhotosPaneView(), new TayOs.Components.Panes.Settings.ConnectionsPaneView()]));
        ui.AddCurrentUser();
        return ui;
    }

    public static PhotoLibraryAccount Account(string alias, string name = "Home photos") => new(alias, name, "Photo server");

    public static PhotoItem Photo(int index, PhotoKind kind = PhotoKind.Photo) =>
        new($"{index:D8}-0000-4000-8000-000000000000", kind, new DateOnly(2025, 7, 4));

    public static IEnumerable<PhotoItem> Many(int count) => Enumerable.Range(0, count).Select(index => Photo(index));

    public const string AlbumId = "7a8b9c0d-1e2f-4a3b-8c4d-5e6f7a8b9c0d";

    private sealed class FailOnControlError : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => ValueTask.FromException(exception);
    }

    private sealed class FakeImageLinks : IAccountImageLinks
    {
        public ValueTask<string?> GetUrlAsync(AccountImageReference image, CancellationToken ct) =>
            ValueTask.FromResult<string?>($"{IAccountImageLinks.RoutePrefix}/{image.AccountAlias}.{image.Image.Key}.{image.Image.Variant}");
    }
}

/// <summary>
/// Scripted photo reads: <see cref="Photos"/> holds each collection (an album ID, or "recent") and pages are served in
/// slices of <see cref="PhotoLibraryLimits.PageSize"/> with the next offset as the cursor.
/// </summary>
internal sealed class PhotosInputs(params PhotoLibraryAccount[] accounts) : IPhotosPaneInputs
{
    public PhotosPaneData Data { get; set; } = new(accounts, []);
    public Dictionary<string, List<PhotoAlbum>> Albums { get; } = [];
    public Dictionary<string, List<PhotoItem>> Photos { get; } = [];
    public PhotoLibraryFailure? PageFailure { get; set; }
    public PhotoLibraryFailure? AlbumsFailure { get; set; }

    /// <summary>When set, every page repeats the collection's items and always has a next page.</summary>
    public bool Endless { get; set; }

    public Uri? LinkBase { get; set; } = new("https://photos.example.test/");
    public List<(string Alias, string Collection, string? Cursor)> PageReads { get; } = [];
    public List<(string Alias, string Collection)> Refreshes { get; } = [];

    /// <summary>Pages returned, in order, before the scripted collections are read.</summary>
    public Queue<PhotoPage> ScriptedPages { get; } = [];

    public Task<PhotosPaneData> ReadAccountsAsync(CancellationToken ct) => Task.FromResult(Data);

    public Task<IReadOnlyList<PhotoAlbum>> ReadAlbumsAsync(string alias, CancellationToken ct) => AlbumsFailure is { } failure
        ? Task.FromException<IReadOnlyList<PhotoAlbum>>(new PhotoLibraryException(failure))
        : Task.FromResult<IReadOnlyList<PhotoAlbum>>([.. Albums.GetValueOrDefault(alias) ?? []]);

    public Task<PhotoPage> ReadPageAsync(string alias, PhotoCollection collection, string? cursor, CancellationToken ct)
    {
        var key = collection.AlbumId ?? "recent";
        PageReads.Add((alias, key, cursor));
        if (PageFailure is { } failure)
            return Task.FromException<PhotoPage>(new PhotoLibraryException(failure));
        if (ScriptedPages.TryDequeue(out var scripted))
            return Task.FromResult(scripted);
        var start = cursor is null ? 0 : int.Parse(cursor, CultureInfo.InvariantCulture);
        var items = Photos.GetValueOrDefault(key) ?? [];
        if (Endless)
        {
            var page = Enumerable.Range(start, PhotoLibraryLimits.PageSize).Select(index => PhotosFakes.Photo(index)).ToArray();
            return Task.FromResult(new PhotoPage(page, (start + PhotoLibraryLimits.PageSize).ToString(CultureInfo.InvariantCulture)));
        }
        var slice = items.Skip(start).Take(PhotoLibraryLimits.PageSize).ToArray();
        var next = start + PhotoLibraryLimits.PageSize < items.Count
            ? (start + PhotoLibraryLimits.PageSize).ToString(CultureInfo.InvariantCulture)
            : null;
        return Task.FromResult(new PhotoPage(slice, next));
    }

    public Task<IPhotoLinks?> ReadLinksAsync(string alias, CancellationToken ct) => Task.FromResult<IPhotoLinks?>(new Links(this));

    public Task RefreshAsync(string alias, PhotoCollection collection, CancellationToken ct)
    {
        Refreshes.Add((alias, collection.AlbumId ?? "recent"));
        return Task.CompletedTask;
    }

    private sealed class Links(PhotosInputs inputs) : IPhotoLinks
    {
        public Uri? WebLink(string photoKey) => inputs.LinkBase is { } server ? new Uri(server, $"photos/{photoKey}") : null;
        public Uri? AlbumLink(string albumId) => inputs.LinkBase is { } server ? new Uri(server, $"albums/{albumId}") : null;
    }
}
