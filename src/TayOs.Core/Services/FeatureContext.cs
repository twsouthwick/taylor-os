namespace TayOs.Services;

/// <summary>The setup a feature host is built with. Only the chain sees it; the finished host never exposes it.</summary>
public interface IFeatureContext<out THost> where THost : IFeatureHost
{
    THost Host { get; }
    IServiceProvider Services { get; }

    /// <summary>Transfers ownership of a resource to this host, not to the provider or the DI container.</summary>
    void RegisterForDispose(IAsyncDisposable resource) => FeatureHostLifetime.Register(Host, resource);
}

/// <summary>One link in the chain that builds a host's features.</summary>
public interface IFeatureProvider<in TContext>
{
    ValueTask AddFeaturesAsync(TContext context, Func<ValueTask> next, CancellationToken ct);
}
