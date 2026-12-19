using Microsoft.Extensions.Logging;
using TayOs.Models;

namespace TayOs.Components.Panes.Workstreams;

public sealed class JobLogState(ILogger logger) : IDisposable
{
    private string? _jobId;
    private Func<string, CancellationToken, Task<IReadOnlyList<JobLogEntry>?>>? _reader;
    private CancellationTokenSource? _pending;
    private (DateTimeOffset UpdatedAt, bool IsTerminal) _pendingVersion;
    private DateTimeOffset? _loadedTerminalAt;
    private bool _disposed;

    public IReadOnlyList<JobLogEntry>? Entries { get; private set; }
    public bool Loading { get; private set; } = true;

    public async Task LoadAsync(WorkItemProgress item, Func<string, CancellationToken, Task<IReadOnlyList<JobLogEntry>?>> read)
    {
        if (_disposed)
        {
            return;
        }

        var version = (item.UpdatedAt, item.IsTerminal);
        var terminalAt = item.IsTerminal ? item.UpdatedAt : (DateTimeOffset?)null;
        if (_jobId != item.Id || _reader != read)
        {
            _jobId = item.Id;
            _reader = read;
            Entries = null;
            Loading = true;
        }
        else if ((terminalAt.HasValue && terminalAt == _loadedTerminalAt) || (_pending is not null && version == _pendingVersion))
        {
            return;
        }

        using var request = new CancellationTokenSource();
        var previous = _pending;
        _pending = request;
        _pendingVersion = version;
        _loadedTerminalAt = null;
        try
        {
            previous?.Cancel();
            var entries = await read(item.Id, request.Token);
            if (!request.IsCancellationRequested)
            {
                Entries = entries;
                Loading = false;
                _loadedTerminalAt = entries is not null ? terminalAt : null;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (request.IsCancellationRequested)
        {
            logger.LogDebug(exception, "Discarding a failed read for an obsolete job log.");
        }
        finally
        {
            if (_pending == request)
            {
                _pending = null;
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _pending?.Cancel();
    }
}
