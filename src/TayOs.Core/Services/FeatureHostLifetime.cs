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
        private bool _released;

        internal void Register(IAsyncDisposable resource)
        {
            lock (owner._gate)
            {
                ObjectDisposedException.ThrowIf(_released || owner._disposed, this);
                (_resources ??= []).Add(resource);
                owner._hosts.Add(this);
            }
        }

        internal ValueTask ReleaseAsync() =>
            TakeResources() is { } resources ? DisposeResourcesAsync(resources) : ValueTask.CompletedTask;

        internal void Release()
        {
            // Synchronous callers must not run async disposal on their synchronization context.
            if (TakeResources() is { } resources)
                Task.Run(async () => await DisposeResourcesAsync(resources)).GetAwaiter().GetResult();
        }

        private List<IAsyncDisposable>? TakeResources()
        {
            lock (owner._gate)
            {
                if (_released)
                    return null;
                _released = true;
                var resources = _resources;
                _resources = null;
                owner._hosts.Remove(this);
                return resources;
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
