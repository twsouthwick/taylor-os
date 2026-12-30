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
    public async Task TheChainRunsCompatibleLinksInOrderUsingTheContextScope()
    {
        // Arrange
        var builder = CreateBuilder();
        builder.Services.AddScoped<ScopedValue>();
        builder.Services.AddScoped<Seed>();
        builder.TayOs
            .AddFeatureProvider<ITestContext, Decorate>(order: 10)
            .AddFeatureProvider<IFeatureContext<IFeatureHost>, Seed>()
            .AddFeatureProvider<ITestContext, Remove>()
            .AddFeatureProvider<ITestContext, Decorate>(order: -10)
            .AddFeatureProvider<ITestContext, Wrap>(order: -1)
            .AddFeatureProvider<IOtherContext, Fail>();

        using var services = builder.Services.BuildServiceProvider(validateScopes: true);
        using var scope = services.CreateScope();
        using var otherScope = services.CreateScope();
        var chain = otherScope.ServiceProvider.GetRequiredService<IFeatureChain<ITestContext>>();
        var context = new TestFeatureContext(scope.ServiceProvider);

        // Act
        await chain.AddFeaturesAsync(context, CancellationToken.None);

        // Assert
        var outer = Assert.IsType<Outer>(context.Host.Features.Get<IFeature>());
        var decorator = Assert.IsType<Wrapped>(outer.Inner);
        var original = Assert.IsType<Original>(decorator.Inner);
        Assert.Same(scope.ServiceProvider.GetRequiredService<ScopedValue>(), original.Value);
        Assert.Null(context.Host.Features.Get<Marker>());
        Assert.Same(scope.ServiceProvider.GetRequiredService<Decorate>(), otherScope.ServiceProvider.GetRequiredService<Decorate>());
    }

    [Fact]
    public async Task AProviderThatStopsTheChainDoesNotResolveLaterProviders()
    {
        // Arrange
        var builder = CreateBuilder();
        builder.Services.AddSingleton<IFeatureProviderResolver, StopAfterFirstResolver>();
        builder.TayOs.AddFeatureProvider<ITestContext, Stop>().AddFeatureProvider<ITestContext, Fail>();
        using var services = builder.Services.BuildServiceProvider();
        var chain = services.GetRequiredService<IFeatureChain<ITestContext>>();
        var context = new TestFeatureContext(null!);

        // Act
        await chain.AddFeaturesAsync(context, CancellationToken.None);

        // Assert
        Assert.NotNull(context.Host.Features.Get<Marker>());
    }

    [Fact]
    public async Task PropagatesTheLinkExceptionAndDoesNotRunLaterLinks()
    {
        var builder = CreateBuilder();
        builder.Services.AddScoped<ScopedValue>();
        builder.TayOs
            .AddFeatureProvider<ITestContext, RegisterResource>(order: -2)
            .AddFeatureProvider<ITestContext, Fail>(order: -1)
            .AddFeatureProvider<IFeatureContext<IFeatureHost>, Seed>();

        using var services = builder.Services.BuildServiceProvider(validateScopes: true);
        using var scope = services.CreateScope();
        var lifetime = scope.ServiceProvider.GetRequiredService<FeatureHostLifetime>();
        var context = new TestFeatureContext(scope.ServiceProvider, lifetime.CreateFeatures());
        var chain = services.GetRequiredService<IFeatureChain<ITestContext>>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            chain.AddFeaturesAsync(context, CancellationToken.None).AsTask());

        Assert.Same(Fail.Error, error);
        Assert.Null(context.Host.Features.Get<IFeature>());
        Assert.True(context.Host.Features.GetRequiredFeature<Resource>().Disposed);
    }

    [Fact]
    public async Task ReplacingAndRemovingKeyedHostsReleaseOnlyTheirOwnResourcesInReverseOrder()
    {
        var failures = new List<Exception>();
        var released = new List<string>();
        var lifetime = new FeatureHostLifetime(failures.Add);
        ITestContext Context() => new TestFeatureContext(null!, lifetime.CreateFeatures());
        var parent = Context();
        var original = Context();
        var replacement = Context();
        var other = Context();
        var failure = new InvalidOperationException("Disposal failed.");
        parent.RegisterForDispose(new Resource(() => released.Add("parent")));
        original.RegisterForDispose(new Resource(() => released.Add("first")));
        original.RegisterForDispose(new Resource(() =>
        {
            released.Add("second");
            throw failure;
        }));
        original.RegisterForDispose(new Resource(() => released.Add("third")));
        replacement.RegisterForDispose(new Resource(() => released.Add("replacement")));
        other.RegisterForDispose(new Resource(() => released.Add("other")));

        var features = parent.Host.Features;
        features.AddKeyed("entry", original.Host);
        features.AddKeyed("other", other.Host);
        await features.SetKeyedAsync("entry", original.Host);
        Assert.Empty(released);

        await features.SetKeyedAsync("entry", replacement.Host);
        Assert.Equal(["third", "second", "first"], released);
        Assert.Same(failure, Assert.Single(failures));
        Assert.Equal([replacement.Host, other.Host], features.GetAll<TestHost>());

        Assert.True(features.RemoveKeyed<TestHost>("entry"));
        Assert.Equal(["third", "second", "first", "replacement"], released);

        await lifetime.DisposeAsync();
        Assert.Equal(6, released.Count);
        Assert.Contains("parent", released);
        Assert.Contains("other", released);
    }

    [Fact]
    public async Task ScopeDisposalWaitsForAKeyedHostAlreadyBeingReleased()
    {
        var lifetime = new FeatureHostLifetime(error => throw new InvalidOperationException("Unexpected disposal error.", error));
        ITestContext context = new TestFeatureContext(null!, lifetime.CreateFeatures());
        var resource = new GatedResource();
        context.RegisterForDispose(resource);
        var userFeatures = new FeatureCollection();
        userFeatures.AddKeyed("entry", context.Host);

        var removing = userFeatures.RemoveKeyedAsync<TestHost>("entry").AsTask();
        var releasingAgain = FeatureHostLifetime.ReleaseAsync(context.Host).AsTask();
        var closingScope = lifetime.DisposeAsync().AsTask();
        try
        {
            Assert.Equal(1, resource.Disposals);
            Assert.False(releasingAgain.IsCompleted);
            Assert.False(closingScope.IsCompleted);
        }
        finally
        {
            resource.Finish.SetResult();
            await Task.WhenAll(removing, releasingAgain, closingScope);
        }

        Assert.Equal(1, resource.Disposals);
    }

    private static HostApplicationBuilder CreateBuilder() =>
        Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });

    private interface ITestContext : IFeatureContext<TestHost>;
    private interface IOtherContext : IFeatureContext<TestHost>;
    private sealed class TestFeatureContext(IServiceProvider services, IFeatureCollection? features = null) : ITestContext
    {
        public IServiceProvider Services => services;
        public TestHost Host { get; } = new(features ?? new FeatureCollection());
    }

    private sealed class TestHost(IFeatureCollection features) : IFeatureHost
    {
        public IFeatureCollection Features => features;
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class ScopedValue;
    private sealed class Marker;

    private sealed class Stop : IFeatureProvider<ITestContext>
    {
        public ValueTask AddFeaturesAsync(ITestContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set(new Marker());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StopAfterFirstResolver : IFeatureProviderResolver
    {
        public TProvider Resolve<TContext, TProvider>(TContext context)
            where TContext : IFeatureContext<IFeatureHost>
            where TProvider : class, IFeatureProvider<TContext> =>
            new Stop() is TProvider provider ? provider : throw new InvalidOperationException("A later provider was resolved.");
    }
    private interface IFeature;
    private sealed record Original(ScopedValue Value) : IFeature;
    private sealed record Wrapped(IFeature Inner) : IFeature;
    private sealed record Outer(IFeature Inner) : IFeature;

    private sealed class Seed(ScopedValue value) : IFeatureProvider<IFeatureContext<IFeatureHost>>
    {
        public ValueTask AddFeaturesAsync(IFeatureContext<IFeatureHost> context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set<IFeature>(new Original(value));
            context.Host.Features.Set(new Marker());
            return next();
        }
    }

    private sealed class Remove : IFeatureProvider<ITestContext>
    {
        public ValueTask AddFeaturesAsync(ITestContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set<Marker>(null);
            return next();
        }
    }

    private sealed class Decorate : IFeatureProvider<ITestContext>
    {
        public ValueTask AddFeaturesAsync(ITestContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var features = context.Host.Features;
            features.Set<IFeature>(new Wrapped(features.GetRequiredFeature<IFeature>()));
            return next();
        }
    }

    private sealed class Wrap : IFeatureProvider<ITestContext>
    {
        public async ValueTask AddFeaturesAsync(ITestContext context, Func<ValueTask> next, CancellationToken ct)
        {
            Assert.Null(context.Host.Features.Get<IFeature>());
            await next();
            context.Host.Features.Set<IFeature>(new Outer(context.Host.Features.GetRequiredFeature<IFeature>()));
        }
    }

    private sealed class RegisterResource : IFeatureProvider<ITestContext>
    {
        public ValueTask AddFeaturesAsync(ITestContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var resource = new Resource(() => { });
            context.Host.Features.Set(resource);
            context.RegisterForDispose(resource);
            return next();
        }
    }

    private sealed class Resource(Action release) : IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public async ValueTask DisposeAsync()
        {
            await Task.Yield();
            Disposed = true;
            release();
        }
    }

    private sealed class GatedResource : IAsyncDisposable
    {
        public TaskCompletionSource Finish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals { get; private set; }

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return new(Finish.Task);
        }
    }

    private sealed class Fail : IFeatureProvider<IFeatureContext<IFeatureHost>>
    {
        public static InvalidOperationException Error { get; } = new("Link failed.");

        public ValueTask AddFeaturesAsync(IFeatureContext<IFeatureHost> context, Func<ValueTask> next, CancellationToken ct) => throw Error;
    }
}
