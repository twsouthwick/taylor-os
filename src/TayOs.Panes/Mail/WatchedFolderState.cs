using Microsoft.AspNetCore.Components.Web.Virtualization;
using Microsoft.Extensions.Logging;
using TayOs.Mail;

namespace TayOs.Components.Panes.Mail;

public sealed record WatchedFolderRoute(SavedMailFolder Folder, IReadOnlyList<MailFolderPathItem> Path);

internal sealed class WatchedFolderState(MailPaneSession session, IMailFolderBrowsing browsing)
{
    private sealed record PathLookup(SavedMailFolderVersion Version, IReadOnlyList<MailFolderPathItem>? Path, DateTimeOffset RetryAfter);

    private readonly Dictionary<MailFolderKey, PathLookup> _paths = [];
    private int _readingVersion;
    private string? _messageId;
    private int _reloadVersion;

    public IReadOnlyList<WatchedFolderRoute> Folders { get; private set; } = [];
    public MailFolderKey? Key { get; private set; }
    public WatchedFolderRoute? Active => Folders.FirstOrDefault(route => route.Folder.Key == Key);
    public SavedFolderReading? Reading { get; private set; }
    public bool LoadingMessage { get; private set; }
    public string? FolderNotice { get; private set; }
    public string? ReadingNotice { get; private set; }
    public string Search { get; private set; } = "";
    public int Revision { get; private set; }
    public (string Alias, string MessageId)? Selected => Key is { } key && _messageId is { } id ? (key.Alias, id) : null;

    public void Open(MailFolderKey key)
    {
        if (Key != key)
        {
            Key = key;
            Search = "";
            ClearReading();
        }
    }

    public void SetSearch(string search)
    {
        Search = search;
        Revision++;
        ClearReading();
    }

    public async Task ReloadAsync()
    {
        var version = ++_reloadVersion;
        FolderNotice = null;
        try
        {
            var folders = await browsing.ListAsync(session.Lifetime);
            if (version != _reloadVersion || session.Lifetime.IsCancellationRequested)
            {
                return;
            }
            var previous = Active;
            Folders = Routes(folders, _paths);
            if (Key is not null && Active is null)
            {
                Key = null;
                ClearReading();
            }
            else if (previous?.Folder.Version != Active?.Folder.Version)
            {
                ClearReading();
            }
            Revision++;
            await session.RenderAsync();

            if (Key is { } active && _messageId is { } messageId)
            {
                var readingVersion = _readingVersion;
                var preview = await browsing.ReadPreviewAsync(active, messageId, session.Lifetime);
                if (version == _reloadVersion && readingVersion == _readingVersion && !session.Lifetime.IsCancellationRequested)
                {
                    if (preview is null)
                    {
                        ClearReading();
                        ReadingNotice = "This message is no longer in the saved folder.";
                    }
                    else if (Reading is { IsPreview: false } reading)
                    {
                        Reading = reading with { Message = preview.Message };
                    }
                    else if (!LoadingMessage)
                    {
                        Reading = preview;
                    }
                }
            }
            var paths = new Dictionary<MailFolderKey, PathLookup>();
            foreach (var folder in folders)
            {
                if (FindPath(folder, _paths) is { } existing && (existing.Path is not null || session.Time.GetUtcNow() < existing.RetryAfter))
                {
                    paths.Add(folder.Key, existing);
                    continue;
                }
                var path = await browsing.GetPathAsync(folder.Key, session.Lifetime);
                if (version != _reloadVersion || session.Lifetime.IsCancellationRequested)
                {
                    return;
                }
                paths.Add(folder.Key, new(folder.Version, path, session.Time.GetUtcNow().AddMinutes(1)));
            }
            _paths.Clear();
            foreach (var (key, path) in paths)
            {
                _paths.Add(key, path);
            }
            Folders = Routes(folders, _paths);
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not refresh saved mail folders.");
            if (version == _reloadVersion)
            {
                FolderNotice = "Saved mail folders could not be refreshed.";
            }
        }
    }

    public async ValueTask<ItemsProviderResult<PaneInboxMessage>> ProvideAsync(MailFolderKey folder, ItemsProviderRequest request)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime, request.CancellationToken);
        var revision = Revision;
        try
        {
            var page = await browsing.SearchAsync(folder, Search, request.StartIndex, request.Count, operation.Token);
            return new(page.Messages.Select(m => new PaneInboxMessage(folder.Alias, m.Id, m.Sender, m.Subject,
                m.ReceivedAt, m.IsRead, null, null, m.IsRead ? "Read" : "Unread")), page.Total);
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception) && !operation.IsCancellationRequested)
        {
            session.Logger.LogWarning(exception, "Could not load saved folder messages.");
            if (Key == folder && revision == Revision)
            {
                ReadingNotice = "Folder messages could not be loaded. Change the search or reopen the folder to try again.";
                await session.RenderAsync();
            }
            return new([], 0);
        }
    }

    public async Task ReadAsync(MailFolderKey key, string messageId)
    {
        if (Key != key)
        {
            return;
        }
        ClearReading();
        _messageId = messageId;
        var version = _readingVersion;
        LoadingMessage = true;
        try
        {
            var reading = await browsing.ReadAsync(key, messageId, session.Lifetime);
            if (version == _readingVersion && !session.Lifetime.IsCancellationRequested)
            {
                Reading = reading;
                ReadingNotice = reading is null ? "This message is no longer in the saved folder." : null;
            }
        }
        catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (session.Failures.IsTransient(exception))
        {
            session.Logger.LogWarning(exception, "Could not open a saved folder message.");
            if (version == _readingVersion)
            {
                ReadingNotice = "The message could not be loaded. Try opening it again.";
            }
        }
        finally
        {
            if (version == _readingVersion)
            {
                LoadingMessage = false;
            }
        }
    }

    public void ClearReading()
    {
        _readingVersion++;
        _messageId = null;
        LoadingMessage = false;
        Reading = null;
        ReadingNotice = null;
    }

    private static WatchedFolderRoute[] Routes(IReadOnlyList<SavedMailFolder> folders,
        Dictionary<MailFolderKey, PathLookup> paths) =>
        [.. folders.Select(folder => new WatchedFolderRoute(folder,
            FindPath(folder, paths)?.Path ?? [new(folder.Key.FolderId, folder.Name)]))];

    private static PathLookup? FindPath(SavedMailFolder folder, Dictionary<MailFolderKey, PathLookup> paths) =>
        paths.TryGetValue(folder.Key, out var lookup) && lookup.Version == folder.Version ? lookup : null;
}
