using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Images;
using TayOs.Models;
using TayOs.Photos;
using TayOs.Services;

namespace TayOs.Components.Panes.Photos;

/// <summary>
/// Lists the selected account's albums and shows a virtualized grid of the recent library or one album. Pages are read on
/// demand as the grid scrolls, at most <see cref="PhotoLibraryLimits.MaxPages"/> per collection. Selecting a photo opens its
/// preview with a link into the provider's own app when the server has an https address. Nothing here changes photos.
/// </summary>
public sealed class PhotosTab : ControlPane
{
    private const string RecentKey = "recent";

    private IPhotosPaneInputs Inputs => RequireUserFeature<IPhotosPaneInputs>();
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;
    [Inject] private ILogger<PhotosTab> Logger { get; set; } = default!;

    private PhotosPaneData? _data;
    private bool _loadFailed, _refreshing;
    private int _loadVersion, _gridVersion;
    private string? _alias;
    private IReadOnlyList<PhotoAlbum>? _albums;
    private PhotoLibraryFailure? _albumsFailure;
    private IPhotoLinks? _links;
    private PhotoCollection _collection = PhotoCollection.Recent;
    private GridState? _grid;
    private PhotoItem? _preview;

    protected override string DetailBackLabel => "Back to photos";
    protected override EventCallback DetailBack => Handle(ClosePreviewAsync);
    protected override string DetailLabel => "Photo";
    protected override string? RailSummary => _data is null ? null : CollectionTitle;

    protected override async Task OnInitializedAsync()
    {
        Watch([ChangeTopic.Account(), IUserProviders.Changed], LoadAsync);
        await LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_loadFailed)
        {
            yield return new PaneStateControl("photos-load-failed", PaneRegion.Main, PaneStateKind.Error,
                "Photos are temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }
        if (_data is not { } data)
        {
            yield return new PaneStateControl("photos-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading photos…");
            yield break;
        }

        foreach (var gap in data.MissingAccess)
            yield return new PaneStateControl($"photos-access-{gap.Alias}", PaneRegion.Top, PaneStateKind.Notice,
                $"{gap.DisplayName} doesn't have Photos access.", AccountSetupLinks.Action(PhotosPaneView.PaneId));
        if (Account is not { } account)
        {
            if (data.MissingAccess.Count == 0)
                yield return new PaneStateControl("photos-no-accounts", PaneRegion.Main, PaneStateKind.Empty,
                    "No accounts with Photos access are connected.", AccountSetupLinks.Action(PhotosPaneView.PaneId));
            yield break;
        }

        yield return new PaneButtonControl("photos-refresh", PaneRegion.CommandActions, new("Refresh", Handle(RefreshAsync))
        {
            Kind = PaneActionKind.Refresh, Busy = _refreshing, Disabled = _refreshing, AccessibleLabel = "Refresh photos"
        });

        if (data.Accounts.Count > 1)
            yield return PaneControl.For<PhotoChoiceList, PhotoChoicesModel>("photos-accounts", PaneRegion.Rail,
                new("Accounts", "photos-accounts-title", [.. data.Accounts.Select(choice => new PhotoChoice(choice.Alias,
                    choice.DisplayName, choice.ProviderLabel, choice.Alias == account.Alias, Bind(choice.Alias, SelectAccountAsync)))]));

        yield return PaneControl.For<PhotoChoiceList, PhotoChoicesModel>("photos-albums", PaneRegion.Rail,
            new("Albums", "photos-albums-title", [
                new(RecentKey, "Recent", null, _collection.AlbumId is null, Bind(PhotoCollection.Recent, SelectCollectionAsync)),
                .. (_albums ?? []).Select(album => new PhotoChoice(album.Id, album.Name, Count(album.PhotoCount),
                    _collection.AlbumId == album.Id, Bind(PhotoCollection.Album(album.Id), SelectCollectionAsync)))
            ]));
        if (_albumsFailure is { } albumsFailure)
            yield return Failure("photos-albums-failed", PaneRegion.Rail, account, albumsFailure, "Albums couldn't be loaded.",
                Handle(ReloadAlbumsAsync));

        foreach (var control in DescribeGrid(account))
            yield return control;

        if (_preview is { } preview)
        {
            var link = _links?.WebLink(preview.Key);
            yield return PaneControl.For<PhotoPreview, PhotoPreviewModel>("photos-preview", PaneRegion.Detail,
                new(new(account.Alias, new ImageRef(preview.Key, ImageVariant.Preview, preview.Placeholder), PhotoCaptions.Describe(preview)),
                    PhotoCaptions.Describe(preview), preview.Kind, link, $"Open in {account.ProviderLabel}",
                    new("Close", Handle(ClosePreviewAsync)) { AccessibleLabel = "Close the preview" }));
        }
    }

    private IEnumerable<PaneControl> DescribeGrid(PhotoLibraryAccount account)
    {
        if (_grid is not { } grid || !grid.FirstPageRead || grid.Items.Count == 0 && grid.Failure is not null)
        {
            if (_grid?.Failure is { } firstFailure)
                yield return Failure("photos-grid-failed", PaneRegion.Main, account, firstFailure, "Photos couldn't be loaded.",
                    Handle(RetryGridAsync));
            else
                yield return new PaneStateControl("photos-grid-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading photos…");
            yield break;
        }

        if (grid.Items.Count == 0)
        {
            yield return new PaneStateControl("photos-empty", PaneRegion.Main, PaneStateKind.Empty,
                _collection.AlbumId is null ? "No photos yet." : "This album has no photos.");
            yield break;
        }

        if (grid.Failure is { } failure)
            yield return Failure("photos-more-failed", PaneRegion.Top, account, failure, "More photos couldn't be loaded.",
                Handle(RetryGridAsync));
        if (grid.ReachedLimit)
        {
            var link = _collection.AlbumId is { } albumId ? _links?.AlbumLink(albumId) : null;
            yield return new PaneStateControl("photos-limit", PaneRegion.Top, PaneStateKind.Notice,
                $"Showing the newest {PhotoLibraryLimits.MaxPhotos:N0} photos. Open {account.ProviderLabel} to see more.",
                link is null ? null : new($"Open in {account.ProviderLabel}", default) { Href = link.AbsoluteUri });
        }

        yield return PaneControl.For<PhotoGrid, PhotoGridModel>("photos-grid", PaneRegion.Main,
            new($"{account.Alias}:{_collection.AlbumId ?? RecentKey}:{grid.Version}", CollectionTitle, "photos-grid-title", account.Alias,
                grid.LoadRowsAsync, item => Bind(item, OpenPreviewAsync)) { Revision = grid.Revision });
    }

    private PhotoLibraryAccount? Account => _data?.Accounts.FirstOrDefault(account => account.Alias == _alias);

    private string CollectionTitle => _collection.AlbumId is { } albumId
        ? _albums?.FirstOrDefault(album => album.Id == albumId)?.Name ?? "Album"
        : "Recent";

    private static string Count(int count) => count == 1 ? "1 photo" : $"{count:N0} photos";

    private PaneStateControl Failure(string id, PaneRegion region, PhotoLibraryAccount account, PhotoLibraryFailure failure,
        string text, EventCallback retry) => failure switch
        {
            PhotoLibraryFailure.Reconnect => new(id, region, PaneStateKind.Error,
                $"{account.DisplayName}: The server rejected the saved sign-in. Reconnect it in Accounts.",
                new("Update in Accounts", default) { Href = Routes.Href(AccountSetupLinks.Account(account.Alias)), SameTab = true }),
            PhotoLibraryFailure.Throttled => new(id, region, PaneStateKind.Error,
                $"{text} {account.ProviderLabel} asked Taylor OS to slow down. Try again in a few minutes.", new("Try again", retry)),
            PhotoLibraryFailure.NotFound => new(id, region, PaneStateKind.Error, $"{text} It isn't available any more.",
                new("Try again", retry)),
            _ => new(id, region, PaneStateKind.Error, $"{text} {account.ProviderLabel} couldn't be reached.", new("Try again", retry)),
        };

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            var data = await Inputs.ReadAccountsAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            (_data, _loadFailed) = (data, false);
            var alias = data.Accounts.Any(account => account.Alias == _alias) ? _alias : data.Accounts.FirstOrDefault()?.Alias;
            // A reload can mean the selected account reconnected, so its albums, photos and links are read again; only the
            // selected collection is kept, and only for the same account.
            if (alias != _alias)
                (_alias, _collection) = (alias, PhotoCollection.Recent);
            await OpenAccountAsync(version);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Cannot load photo accounts ({FailureType}).", ex.GetType().Name);
            if (version == _loadVersion)
                (_data, _loadFailed) = (null, true);
        }
    }

    private async Task OpenAccountAsync(int version)
    {
        (_albums, _albumsFailure, _links, _preview, _grid) = (null, null, null, null, null);
        CloseDetail();
        if (_alias is not { } alias)
            return;
        var links = Inputs.ReadLinksAsync(alias, Lifetime);
        await Task.WhenAll(ReadAlbumsAsync(alias, version), StartGridAsync());
        var read = await links;
        if (version == _loadVersion && alias == _alias)
            _links = read;
    }

    private async Task ReadAlbumsAsync(string alias, int version)
    {
        try
        {
            var albums = await Inputs.ReadAlbumsAsync(alias, Lifetime);
            if (version == _loadVersion && alias == _alias)
                (_albums, _albumsFailure) = (albums, null);
        }
        catch (PhotoLibraryException ex)
        {
            if (version == _loadVersion && alias == _alias)
                (_albums, _albumsFailure) = ([], ex.Failure);
        }
    }

    private Task ReloadAlbumsAsync() => _alias is { } alias ? ReadAlbumsAsync(alias, _loadVersion) : Task.CompletedTask;

    private Task SelectAccountAsync(string alias)
    {
        if (alias == _alias || _data?.Accounts.Any(account => account.Alias == alias) != true)
            return Task.CompletedTask;
        (_alias, _collection) = (alias, PhotoCollection.Recent);
        return OpenAccountAsync(_loadVersion);
    }

    private Task SelectCollectionAsync(PhotoCollection collection)
    {
        if (collection == _collection && _grid is not null)
            return Task.CompletedTask;
        _collection = collection;
        return StartGridAsync();
    }

    /// <summary>Reads the page that failed again, keeping the photos already shown.</summary>
    private async Task RetryGridAsync()
    {
        if (_grid is not { FirstPageRead: true } grid)
        {
            await StartGridAsync();
            return;
        }
        await grid.RetryAsync();
    }

    private async Task RefreshAsync()
    {
        if (_alias is not { } alias || _refreshing)
            return;
        _refreshing = true;
        try
        {
            await Inputs.RefreshAsync(alias, _collection, Lifetime);
            await Task.WhenAll(ReadAlbumsAsync(alias, _loadVersion), StartGridAsync());
        }
        finally
        {
            _refreshing = false;
        }
    }

    /// <summary>Starts the selected collection over and reads its first page, so an empty or failed collection is a state.</summary>
    private async Task StartGridAsync()
    {
        (_preview, _grid) = (null, null);
        CloseDetail();
        if (_alias is not { } alias)
            return;
        var grid = _grid = new GridState(this, alias, _collection, ++_gridVersion);
        await grid.ReadMoreAsync();
    }

    private Task OpenPreviewAsync(PhotoItem item)
    {
        _preview = item;
        ShowDetail();
        return Task.CompletedTask;
    }

    private Task ClosePreviewAsync()
    {
        _preview = null;
        CloseDetail();
        return Task.CompletedTask;
    }

    /// <summary>
    /// One collection's photos, read a page at a time. Reads are serialized, so rows the grid asks for while a page is
    /// loading wait for it rather than reading the same page twice.
    /// </summary>
    private sealed class GridState(PhotosTab tab, string alias, PhotoCollection collection, int version)
    {
        private readonly PhotosTab _tab = tab;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly List<PhotoItem> _items = [];
        private string? _cursor;
        private int _pages;
        private bool _exhausted;

        public int Version { get; } = version;

        /// <summary>Changes when a retry reads more photos, so the grid asks for its rows again without starting over.</summary>
        public int Revision { get; private set; }

        public IReadOnlyList<PhotoItem> Items => _items;
        public bool FirstPageRead => _pages > 0;
        public PhotoLibraryFailure? Failure { get; private set; }
        public bool ReachedLimit => _pages >= PhotoLibraryLimits.MaxPages && _cursor is not null;
        private bool CanReadMore => !_exhausted && Failure is null && _pages < PhotoLibraryLimits.MaxPages;

        /// <summary>
        /// Reads the next page. Providers drop photos they don't show, so a page can be empty with more after it; while
        /// nothing has been found yet, reading continues within <see cref="PhotoLibraryLimits.MaxPages"/>.
        /// </summary>
        public async Task ReadMoreAsync()
        {
            while (await ReadNextAsync(_tab.Lifetime) && _items.Count == 0 && CanReadMore)
            {
            }
        }

        /// <summary>Reads the page that failed again; a new failure is reported in its place.</summary>
        public async Task RetryAsync()
        {
            Failure = null;
            await ReadMoreAsync();
            Revision++;
        }

        public async ValueTask<PhotoGridRows> LoadRowsAsync(int startRow, int count, CancellationToken ct)
        {
            var wanted = (startRow + count) * PhotoGridModel.Columns;
            var (failed, limited) = (Failure, ReachedLimit);
            while (_items.Count < wanted && CanReadMore)
            {
                if (!await ReadNextAsync(ct))
                    break;
            }
            // The pane's notices change only when a read fails or the limit is reached; re-rendering otherwise isn't needed.
            if ((Failure != failed || ReachedLimit != limited) && IsCurrent)
                await _tab.InvokeAsync(_tab.StateHasChanged);

            var rows = new List<IReadOnlyList<PhotoItem>>();
            for (var row = startRow; row < startRow + count && row * PhotoGridModel.Columns < _items.Count; row++)
                rows.Add([.. _items.Skip(row * PhotoGridModel.Columns).Take(PhotoGridModel.Columns)]);
            var total = (_items.Count + PhotoGridModel.Columns - 1) / PhotoGridModel.Columns + (CanReadMore ? 1 : 0);
            return new(rows, total);
        }

        private bool IsCurrent => ReferenceEquals(_tab._grid, this);

        private async Task<bool> ReadNextAsync(CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _tab.Lifetime);
            await _gate.WaitAsync(linked.Token);
            try
            {
                if (!CanReadMore || _pages > 0 && _cursor is null)
                    return false;
                var previous = _pages == 0 ? null : _cursor;
                var page = await _tab.Inputs.ReadPageAsync(alias, collection, previous, linked.Token);
                var known = _items.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
                _items.AddRange(page.Items.Where(item => known.Add(item.Key)));
                (_cursor, _pages) = (page.NextCursor, _pages + 1);
                // An empty page isn't the end: only a missing cursor, or one that doesn't move, is.
                _exhausted = page.NextCursor is null || page.NextCursor == previous;
                return true;
            }
            catch (PhotoLibraryException ex)
            {
                Failure = ex.Failure;
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
