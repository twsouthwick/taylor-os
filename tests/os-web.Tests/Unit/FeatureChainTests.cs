using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class FeatureChainTests
{
    [Fact]
    public async Task RunsCompatibleLinksInOrderUsingTheContextScope()
    {
        var builder = CreateBuilder();
        builder.Services.AddScoped<ScopedValue>();
        builder.TayOs
            .AddFeatureProvider<ITestContext, Decorate>(order: 10)
            .AddFeatureProvider<IFeatureContext<IFeatureHost>, Seed>()
            .AddFeatureProvider<ITestContext, Remove>()
            .AddFeatureProvider<ITestContext, Decorate>(order: -10)
            .AddFeatureProvider<IOtherContext, Fail>();

        using var services = builder.Services.BuildServiceProvider(validateScopes: true);
        using var scope = services.CreateScope();
        using var otherScope = services.CreateScope();
        var chain = otherScope.ServiceProvider.GetRequiredService<IFeatureChain<ITestContext>>();
        var context = new TestFeatureContext(scope.ServiceProvider);

        await chain.AddFeaturesAsync(context, CancellationToken.None);

        var feature = Assert.IsType<Wrapped>(context.Host.Features.Get<IFeature>());
        var original = Assert.IsType<Original>(feature.Inner);
        Assert.Same(scope.ServiceProvider.GetRequiredService<ScopedValue>(), original.Value);
        Assert.Null(context.Host.Features.Get<Marker>());
    }

    [Fact]
    public async Task PropagatesTheLinkExceptionAndDoesNotRunLaterLinks()
    {
        var builder = CreateBuilder();
        builder.Services.AddScoped<ScopedValue>();
        builder.TayOs
            .AddFeatureProvider<ITestContext, Fail>(order: -1)
            .AddFeatureProvider<IFeatureContext<IFeatureHost>, Seed>();

        using var services = builder.Services.BuildServiceProvider(validateScopes: true);
        using var scope = services.CreateScope();
        var context = new TestFeatureContext(scope.ServiceProvider);
        var chain = services.GetRequiredService<IFeatureChain<ITestContext>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            chain.AddFeaturesAsync(context, CancellationToken.None).AsTask());

        Assert.Same(Fail.Error, error);
        Assert.Null(context.Host.Features.Get<IFeature>());
    }

    private static HostApplicationBuilder CreateBuilder() =>
        Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });

    private interface ITestContext : IFeatureContext<TestHost>;
    private interface IOtherContext : IFeatureContext<TestHost>;
    private sealed record TestFeatureContext(IServiceProvider Services) : ITestContext
    {
        public TestHost Host { get; } = new();
    }

    private sealed class TestHost : IFeatureHost
    {
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class ScopedValue;
    private sealed class Marker;
    private interface IFeature;
    private sealed record Original(ScopedValue Value) : IFeature;
    private sealed record Wrapped(IFeature Inner) : IFeature;

    private sealed class Seed(ScopedValue value) : IFeatureProvider<IFeatureContext<IFeatureHost>>
    {
        public ValueTask AddFeaturesAsync(IFeatureContext<IFeatureHost> context, CancellationToken ct)
        {
            context.Host.Features.Set<IFeature>(new Original(value));
            context.Host.Features.Set(new Marker());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Remove : IFeatureProvider<ITestContext>
    {
        public ValueTask AddFeaturesAsync(ITestContext context, CancellationToken ct)
        {
            context.Host.Features.Set<Marker>(null);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Decorate : IFeatureProvider<ITestContext>
    {
        public ValueTask AddFeaturesAsync(ITestContext context, CancellationToken ct)
        {
            var features = context.Host.Features;
            features.Set<IFeature>(new Wrapped(features.GetRequiredFeature<IFeature>()));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Fail : IFeatureProvider<IFeatureContext<IFeatureHost>>
    {
        public static InvalidOperationException Error { get; } = new("Link failed.");

        public ValueTask AddFeaturesAsync(IFeatureContext<IFeatureHost> context, CancellationToken ct) => throw Error;
    }
}
