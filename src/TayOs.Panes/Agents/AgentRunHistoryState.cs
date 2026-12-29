using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;

namespace TayOs.Components.Panes.Agents;

/// <summary>
/// Loaded runs and the selected run, owned by <see cref="AgentsTab"/> so they survive view changes and reloads. Older pages
/// append to the newest one, and a reload refreshes every page already shown.
/// </summary>
internal sealed class AgentRunHistoryState(IAgentRunHistory runs, IPaneFailures failures, ILogger logger, CancellationToken lifetime)
    : IDisposable
{
    private int _listVersion;
    private int _olderVersion;
    // How many pages are shown, so a reload refreshes them all rather than leaving older summaries stale.
    private int _pages = 1;
    private int _detailVersion;
    private CancellationTokenSource? _detailRead;

    /// <summary>The loaded runs, newest first, or null until the first page loads.</summary>
    public IReadOnlyList<AgentRunSummary>? Runs { get; private set; }
    public AgentRunDetail? Detail { get; private set; }
    /// <summary>Where the next older page starts, or null when no older runs remain.</summary>
    public long? NextCursor { get; private set; }
    public bool LoadingOlder { get; private set; }
    public bool OlderFailed { get; private set; }
    public Guid? Selected { get; private set; }
    public bool ListFailed { get; private set; }
    public bool DetailFailed { get; private set; }
    public bool DetailLoading { get; private set; }
    public bool RunQueued { get; private set; }
    public bool Cancelling { get; private set; }
    public string? CancelNotice { get; private set; }
    public PaneStateKind CancelNoticeKind { get; private set; }

    public Task ReloadAsync() => Task.WhenAll(LoadListAsync(), LoadDetailAsync());

    public async Task LoadOlderAsync()
    {
        if (LoadingOlder || NextCursor is not { } cursor)
        {
            return;
        }
        var version = ++_olderVersion;
        LoadingOlder = true;
        OlderFailed = false;
        try
        {
            var page = await runs.ListAsync(cursor, lifetime);
            // A reload that moved the page boundary meanwhile would leave a gap, so only a page that still follows applies.
            if (version == _olderVersion && NextCursor == cursor)
            {
                var known = (Runs ?? []).Select(run => run.Id).ToHashSet();
                Runs = [.. Runs ?? [], .. page.Runs.Where(run => !known.Contains(run.Id))];
                NextCursor = page.NextCursor;
                _pages++;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception))
        {
            logger.LogWarning("Could not load older agent runs ({ExceptionType}).", exception.GetType().Name);
            if (version == _olderVersion) OlderFailed = true;
        }
        finally
        {
            if (version == _olderVersion) LoadingOlder = false;
        }
    }

    public Task SelectAsync(Guid id)
    {
        Clear();
        Selected = id;
        _detailRead = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        return RetryDetailAsync();
    }

    /// <summary>Clears the selected run and abandons its pending read.</summary>
    public void Deselect() => Clear();

    private void Clear()
    {
        _detailVersion++;
        _detailRead?.Cancel();
        _detailRead?.Dispose();
        _detailRead = null;
        RunQueued = false;
        Selected = null;
        Detail = null;
        CancelNotice = null;
        DetailLoading = false;
        DetailFailed = false;
    }

    public void Dispose() => Clear();

    public Task RetryDetailAsync()
    {
        DetailLoading = Detail is null;
        DetailFailed = false;
        return LoadDetailAsync();
    }

    /// <summary>Refreshes the loaded runs and selects <paramref name="id"/>, such as a run that was just started.</summary>
    public Task FollowAsync(Guid id, bool queued)
    {
        var list = LoadListAsync();
        var detail = SelectAsync(id);
        RunQueued = queued;
        return Task.WhenAll(list, detail);
    }

    public async Task LoadListAsync()
    {
        var version = ++_listVersion;
        try
        {
            var page = await runs.ListAsync(null, lifetime);
            List<AgentRunSummary> loaded = [.. page.Runs];
            var cursor = page.NextCursor;
            for (var fetched = 1; fetched < _pages && cursor is { } next && version == _listVersion; fetched++)
            {
                page = await runs.ListAsync(next, lifetime);
                var known = loaded.Select(run => run.Id).ToHashSet();
                loaded.AddRange(page.Runs.Where(run => !known.Contains(run.Id)));
                cursor = page.NextCursor;
            }
            if (version == _listVersion)
            {
                Runs = loaded;
                NextCursor = cursor;
                ListFailed = false;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception))
        {
            logger.LogWarning("Could not load agent history ({ExceptionType}).", exception.GetType().Name);
            if (version == _listVersion) ListFailed = true;
        }
    }

    private async Task LoadDetailAsync()
    {
        if (Selected is not { } id || _detailRead is not { } read)
        {
            return;
        }
        var ct = read.Token;
        var version = ++_detailVersion;
        try
        {
            var detail = await runs.ReadAsync(id, ct);
            if (version == _detailVersion && !ct.IsCancellationRequested)
            {
                Detail = detail;
                DetailFailed = false;
                DetailLoading = false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception))
        {
            logger.LogWarning("Could not load agent run {RunId} ({ExceptionType}).", id, exception.GetType().Name);
            if (version == _detailVersion && !ct.IsCancellationRequested)
            {
                DetailFailed = true;
                DetailLoading = false;
            }
        }
    }

    public async Task CancelAsync(Guid id)
    {
        if (Cancelling || Detail?.Run is not { CanCancel: true } run || run.Id != id)
        {
            return;
        }
        Cancelling = true;
        CancelNotice = null;
        try
        {
            var requested = await runs.CancelAsync(id, lifetime);
            if (Selected == id)
            {
                CancelNoticeKind = PaneStateKind.Notice;
                CancelNotice = requested ? "Cancellation requested." : "The run already ended or cancellation was already requested.";
            }
            await ReloadAsync();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (failures.IsTransient(exception))
        {
            logger.LogWarning("Could not confirm cancellation for agent run {RunId} ({ExceptionType}).", id, exception.GetType().Name);
            if (Selected == id)
            {
                CancelNoticeKind = PaneStateKind.Error;
                CancelNotice = "Couldn't confirm cancellation. Check the run status and try again if it is still active.";
            }
        }
        finally
        {
            Cancelling = false;
        }
    }
}
