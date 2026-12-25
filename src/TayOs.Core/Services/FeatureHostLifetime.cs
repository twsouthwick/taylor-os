using Microsoft.AspNetCore.Http.Features;

namespace TayOs.Services;

/// <summary>Owns the feature resources built within one scope until their hosts are released.</summary>
public sealed class FeatureHostLifetime(Action<Exception> reportFailure) : IAsyncDisposable, IDisposable
{
    private readonly Lock _gate = new();
    private readonly HashSet<OwnedFeatures> _hosts = [];
    private readonly Action<Exception> _reportFailure = reportFailure ?? throw new ArgumentNullException(nameof(reportFailure));
    private bool _disposed;

    public IFeatureCollection CreateFeatures() => new OwnedFeatures(this);

    /// <summary>Releases a host early, without releasing any other hosts in its scope.</summary>
    public static ValueTask ReleaseAsync(IFeatureHost host) =>
        host.Features is OwnedFeatures features ? features.ReleaseAsync() : ValueTask.CompletedTask;

    internal static void Register(IFeatureHost host, IAsyncDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (host.Features is not OwnedFeatures features)
            throw new InvalidOperationException("The host's features were not created by a feature host lifetime.");

        features.Register(resource);
    }

    public ValueTask DisposeAsync() => ReleaseHostsAsync(StopTracking());

    void IDisposable.Dispose()
    {
        var hosts = StopTracking();
        if (hosts.Length > 0)
            Task.Run(async () => await ReleaseHostsAsync(hosts)).GetAwaiter().GetResult();
    }

    private OwnedFeatures[] StopTracking()
    {
        lock (_gate)
        {
            if (_disposed)
                return [];
            _disposed = true;
            return [.. _hosts];
        }
    }

    private static async ValueTask ReleaseHostsAsync(OwnedFeatures[] hosts)
    {
        foreach (var host in hosts)
            await host.ReleaseAsync().ConfigureAwait(false);
    }

    internal static void Release(object item)
    {
        if (item is IFeatureHost { Features: OwnedFeatures features })
            features.Release();
    }

    private sealed class OwnedFeatures(FeatureHostLifetime owner) : FeatureCollection
    {
        private List<IAsyncDisposable>? _resources;
        private Task? _release;

        internal void Register(IAsyncDisposable resource)
        {
            lock (owner._gate)
            {
                ObjectDisposedException.ThrowIf(_release is not null || owner._disposed, this);
                (_resources ??= []).Add(resource);
                owner._hosts.Add(this);
            }
        }

        internal ValueTask ReleaseAsync() => new(BeginRelease(onThreadPool: false));

        internal void Release() => BeginRelease(onThreadPool: true).GetAwaiter().GetResult();

        private Task BeginRelease(bool onThreadPool)
        {
            List<IAsyncDisposable> resources;
            TaskCompletionSource completion;
            lock (owner._gate)
            {
                if (_release is not null)
                    return _release;
                if (_resources is null)
                    return _release = Task.CompletedTask;

                resources = _resources;
                _resources = null;
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _release = completion.Task;
            }

            // Publish the shared task before disposal starts, and don't run user code under the lock.
            if (onThreadPool)
                _ = Task.Run(() => CompleteReleaseAsync(resources, completion));
            else
                _ = CompleteReleaseAsync(resources, completion);
            return completion.Task;
        }

        private async Task CompleteReleaseAsync(List<IAsyncDisposable> resources, TaskCompletionSource completion)
        {
            try
            {
                await DisposeResourcesAsync(resources).ConfigureAwait(false);
                completion.SetResult();
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
            finally
            {
                lock (owner._gate)
                    owner._hosts.Remove(this);
            }
        }

        private async ValueTask DisposeResourcesAsync(List<IAsyncDisposable> resources)
        {
            for (var i = resources.Count - 1; i >= 0; i--)
            {
                try
                {
                    await resources[i].DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    owner._reportFailure(error);
                }
            }
        }
    }
}
