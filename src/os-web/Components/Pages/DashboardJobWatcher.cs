using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Pages;

internal sealed class DashboardJobWatcher(ILogger logger, ITransientFailureDetector transientFailures) : IAsyncDisposable
{
    private readonly List<Task> _watches = [];
    private Task<bool> _initialRead = Task.FromResult(true);
    private long _refreshVersion;
    private bool _watching;
    private bool _disposed;

    public OwnerScope? Owner { get; private set; }
    public IReadOnlyList<WorkItemProgress> WorkItems { get; private set; } = [];
    public string? Error { get; private set; }

    public bool SetOwner(ITayOsUser? user)
    {
        if (_disposed || ReferenceEquals(Owner?.User, user))
        {
            return false;
        }

        var previous = Owner;
        Owner = user is null ? null : new(user);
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

            (IReadOnlyList<WorkItemProgress> Items, string? Error)? rendered = null;
            while (!ct.IsCancellationRequested)
            {
                var token = owner.User.Changes.Watch(ChangeTopic.Jobs);
                var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = token.RegisterChangeCallback(static state => ((TaskCompletionSource)state!).TrySetResult(), wake);

                await RefreshAsync(owner);
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                // Panes watch their own topics, so render only when the jobs or their status message changed. The
                // poll fallback re-reads the jobs too, which catches changes made outside this process.
                if (rendered is not { } last || last.Error != Error || !SameJobs(last.Items, WorkItems))
                {
                    rendered = (WorkItems, Error);
                    await changed();
                }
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

    private static bool SameJobs(IReadOnlyList<WorkItemProgress> left, IReadOnlyList<WorkItemProgress> right) =>
        ReferenceEquals(left, right) || left.Count == right.Count && left.Zip(right).All(pair =>
            // Summaries and recommendations are lists, so compare them by content.
            pair.First with { Summaries = pair.Second.Summaries, Recommendations = pair.Second.Recommendations } == pair.Second
            && pair.First.Summaries.SequenceEqual(pair.Second.Summaries)
            && pair.First.Recommendations.SequenceEqual(pair.Second.Recommendations));

    private async Task RefreshAsync(OwnerScope owner)
    {
        var version = ++_refreshVersion;
        var ct = owner.Token;
        try
        {
            var items = await owner.User.Jobs.GetAllAsync(ct);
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
        catch (Exception exception) when (transientFailures.IsTransient(exception))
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

        public OwnerScope(ITayOsUser user)
        {
            User = user;
            Token = _lifetime.Token;
        }

        public ITayOsUser User { get; }
        public Guid Id => User.Id;
        public CancellationToken Token { get; }

        public void Dispose()
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        }
    }
}
