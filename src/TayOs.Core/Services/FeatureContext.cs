namespace TayOs.Services;

/// <summary>The setup a feature host is built with. Only the chain sees it; the finished host never exposes it.</summary>
public interface IFeatureContext<out THost> where THost : IFeatureHost
{
    THost Host { get; }
    IServiceProvider Services { get; }
}

/// <summary>One link in the chain that builds a host's features.</summary>
public interface IFeatureProvider<in TContext>
{
    ValueTask AddFeaturesAsync(TContext context, CancellationToken ct);
}
