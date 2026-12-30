using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Plugins;

/// <summary>Runs the registered feature providers for a host context.</summary>
public interface IFeatureChain<TContext> where TContext : IFeatureContext<IFeatureHost>
{
    ValueTask AddFeaturesAsync(TContext context, CancellationToken ct);
}

/// <summary>Resolves a registered feature provider from the current host context's scope.</summary>
public interface IFeatureProviderResolver
{
    TProvider Resolve<TContext, TProvider>(TContext context)
        where TContext : IFeatureContext<IFeatureHost>
        where TProvider : class, IFeatureProvider<TContext>;
}

internal sealed class FeatureProviderResolver : IFeatureProviderResolver
{
    public TProvider Resolve<TContext, TProvider>(TContext context)
        where TContext : IFeatureContext<IFeatureHost>
        where TProvider : class, IFeatureProvider<TContext> =>
        context.Services.GetRequiredService<TProvider>();
}

public static class FeatureChainExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddFeatureProvider<TContext, TProvider>(int order = 0)
            where TContext : IFeatureContext<IFeatureHost>
            where TProvider : class, IFeatureProvider<TContext> =>
            Register<TContext, TProvider>(tayOs, order, policy: false);

        /// <summary>Registers a host-owned policy outside every ordinary provider, regardless of its order.</summary>
        public ITayOsBuilder AddFeaturePolicy<TContext, TProvider>()
            where TContext : IFeatureContext<IFeatureHost>
            where TProvider : class, IFeatureProvider<TContext> =>
            Register<TContext, TProvider>(tayOs, order: 0, policy: true);
    }

    private static ITayOsBuilder Register<TContext, TProvider>(ITayOsBuilder tayOs, int order, bool policy)
        where TContext : IFeatureContext<IFeatureHost>
        where TProvider : class, IFeatureProvider<TContext>
    {
        var services = tayOs.Builder.Services;
        services.AddFeatureHostLifetime();
        services.TryAddSingleton<IFeatureProviderResolver, FeatureProviderResolver>();
        services.TryAddSingleton(typeof(IFeatureChain<>), typeof(FeatureChain<>));
        services.TryAddSingleton<TProvider>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFeatureProviderRegistration>(
            new FeatureProviderRegistration<TContext, TProvider>(order, policy)));
        return tayOs;
    }

    extension(IServiceCollection services)
    {
        public IServiceCollection AddFeatureHostLifetime()
        {
            services.TryAddScoped(provider =>
            {
                var logger = provider.GetService<ILogger<FeatureHostLifetime>>();
                return new FeatureHostLifetime(error =>
                {
                    if (logger is null)
                        System.Diagnostics.Trace.TraceError("Failed to dispose a feature host resource: {0}", error);
                    else
                        logger.LogError(error, "Failed to dispose a feature host resource.");
                });
            });
            return services;
        }
    }
}

internal sealed class FeatureChain<TContext>(IEnumerable<IFeatureProviderRegistration> registrations,
    IFeatureProviderResolver providers) : IFeatureChain<TContext>
    where TContext : IFeatureContext<IFeatureHost>
{
    private readonly IFeatureProviderRegistration[] _links = registrations
        .Where(link => link.ContextType.IsAssignableFrom(typeof(TContext)))
        .OrderByDescending(link => link.IsPolicy)
        .ThenBy(link => link.Order)
        .ToArray();

    public async ValueTask AddFeaturesAsync(TContext context, CancellationToken ct)
    {
        try
        {
            await InvokeAsync(0);
        }
        catch
        {
            await FeatureHostLifetime.ReleaseAsync(context.Host);
            throw;
        }

        ValueTask InvokeAsync(int index)
        {
            ct.ThrowIfCancellationRequested();
            return index < _links.Length
                ? _links[index].AddFeaturesAsync(providers, context, () => InvokeAsync(index + 1), ct)
                : ValueTask.CompletedTask;
        }
    }
}

internal interface IFeatureProviderRegistration
{
    Type ContextType { get; }
    int Order { get; }
    bool IsPolicy { get; }
    ValueTask AddFeaturesAsync(IFeatureProviderResolver providers, IFeatureContext<IFeatureHost> context,
        Func<ValueTask> next, CancellationToken ct);
}

internal sealed class FeatureProviderRegistration<TContext, TProvider>(int order, bool policy) : IFeatureProviderRegistration
    where TContext : IFeatureContext<IFeatureHost>
    where TProvider : class, IFeatureProvider<TContext>
{
    public Type ContextType => typeof(TContext);
    public int Order => order;
    public bool IsPolicy => policy;

    public ValueTask AddFeaturesAsync(IFeatureProviderResolver providers, IFeatureContext<IFeatureHost> context,
        Func<ValueTask> next, CancellationToken ct)
    {
        var typedContext = (TContext)context;
        return providers.Resolve<TContext, TProvider>(typedContext).AddFeaturesAsync(typedContext, next, ct);
    }
}
