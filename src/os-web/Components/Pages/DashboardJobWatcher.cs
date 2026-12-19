using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Pages;

internal sealed class DashboardJobWatcher(
    IAgentOrchestratorService orchestrator, IOwnerChanges changes, ILogger logger) : IAsyncDisposable
{
    private readonly List<Task> _watches = [];
    private Task<bool> _initialRead = Task.FromResult(true);
    private long _refreshVersion;
    private bool _watching;
    private bool _disposed;

    public OwnerScope? Owner { get; private set; }
    public IReadOnlyList<WorkItemProgress> WorkItems { get; private set; } = [];
    public string? Error { get; private set; }

    public bool SetOwner(Guid? ownerId)
    {
        if (_disposed || Owner?.Id == ownerId)
        {
            return false;
        }

        var previous = Owner;
        Owner = ownerId is Guid id ? new(id) : null;
        WorkItems = [];
        Error = null;
        _initialRead = Task.FromResult(true);
        _watching = false;
        previous?.Dispose();
        return true;
    }

    public Task RefreshAsync() => Owner is { } owner ? RefreshAsync(owner) : Task.CompletedTask;

    public async Task LoadInitialAsync()
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _initialRead = completion.Task;
        var finished = false;
        try
        {
            await RefreshAsync();
            finished = true;
        }
        finally
        {
            completion.SetResult(finished);
        }
    }

    public void StartWatching(Func<Task> changed, Func<Exception, Task> dispatchError)
    {
        if (_watching || Owner is not { } owner)
        {
            return;
        }

        _watching = true;
        _watches.RemoveAll(task => task.IsCompletedSuccessfully);
        _watches.Add(WatchAsync(owner, _initialRead, changed, dispatchError));
    }

    private async Task WatchAsync(OwnerScope owner, Task<bool> initialRead, Func<Task> changed, Func<Exception, Task> dispatchError)
    {
        var ct = owner.Token;
        try
        {
            if (!await initialRead.WaitAsync(ct))
            {
                return;
            }

            while (!ct.IsCancellationRequested)
            {
                var token = new CompositeChangeToken([
                    changes.Watch(owner.Id, ChangeTopic.Jobs),
                    changes.Watch(owner.Id, ChangeTopic.Account()),
                    changes.Watch(owner.Id, ChangeTopic.Inbox()),
                ]);
                var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.RegisterChangeCallback(static state => ((TaskCompletionSource)state!).TrySetResult(), wake);

                await RefreshAsync(owner);
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                // Other panes use these renders to refresh their own data even if the jobs haven't changed.
                await changed();
                await wake.Task.WaitAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await dispatchError(exception);
        }
    }

    private async Task RefreshAsync(OwnerScope owner)
    {
        var version = ++_refreshVersion;
        var ct = owner.Token;
        try
        {
            var items = await orchestrator.GetAllAsync(owner.Id, ct);
            if (!ct.IsCancellationRequested && version == _refreshVersion)
            {
                WorkItems = items;
                Error = null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (ct.IsCancellationRequested || version != _refreshVersion)
        {
            logger.LogDebug(exception, "Discarding a failed read for an obsolete dashboard snapshot.");
        }
        catch (Exception exception) when (TransientDatabaseFailure.IsTransient(exception))
        {
            logger.LogWarning(exception, "Could not load dashboard jobs.");
            Error = "Job status is temporarily unavailable.";
        }
    }

    public async ValueTask DisposeAsync()
    {
        SetOwner(null);
        _disposed = true;
        await Task.WhenAll(_watches);
    }

    internal sealed class OwnerScope : IDisposable
    {
        private readonly CancellationTokenSource _lifetime = new();

        public OwnerScope(Guid id)
        {
            Id = id;
            Token = _lifetime.Token;
        }

        public Guid Id { get; }
        public CancellationToken Token { get; }

        public void Dispose()
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
    }
}
