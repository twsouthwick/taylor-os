using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;

namespace TayOs.Plugins;

/// <summary>Runs the registered feature providers for a host context.</summary>
public interface IFeatureChain<TContext> where TContext : IFeatureContext<IFeatureHost>
{
    ValueTask AddFeaturesAsync(TContext context, CancellationToken ct);
}

public static class FeatureChainExtensions
{
    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddFeatureProvider<TContext, TProvider>(int order = 0)
            where TContext : IFeatureContext<IFeatureHost>
            where TProvider : class, IFeatureProvider<TContext>
        {
            var services = tayOs.Builder.Services;
            services.TryAddSingleton(typeof(IFeatureChain<>), typeof(FeatureChain<>));
            services.TryAddScoped<TProvider>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IFeatureProviderRegistration>(
                new FeatureProviderRegistration<TContext, TProvider>(order)));
            return tayOs;
        }
    }
}

internal sealed class FeatureChain<TContext>(IEnumerable<IFeatureProviderRegistration> registrations) : IFeatureChain<TContext>
    where TContext : IFeatureContext<IFeatureHost>
{
    private readonly IFeatureProviderRegistration[] _links = registrations
        .Where(link => link.ContextType.IsAssignableFrom(typeof(TContext)))
        .OrderBy(link => link.Order)
        .ToArray();

    public async ValueTask AddFeaturesAsync(TContext context, CancellationToken ct)
    {
        foreach (var link in _links)
        {
            ct.ThrowIfCancellationRequested();
            await link.AddFeaturesAsync(context, ct);
        }
    }
}

internal interface IFeatureProviderRegistration
{
    Type ContextType { get; }
    int Order { get; }
    ValueTask AddFeaturesAsync(IFeatureContext<IFeatureHost> context, CancellationToken ct);
}

internal sealed class FeatureProviderRegistration<TContext, TProvider>(int order) : IFeatureProviderRegistration
    where TContext : IFeatureContext<IFeatureHost>
    where TProvider : class, IFeatureProvider<TContext>
{
    public Type ContextType => typeof(TContext);
    public int Order => order;

    public ValueTask AddFeaturesAsync(IFeatureContext<IFeatureHost> context, CancellationToken ct) =>
        context.Services.GetRequiredService<TProvider>().AddFeaturesAsync((TContext)context, ct);
}
