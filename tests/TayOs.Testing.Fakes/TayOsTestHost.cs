using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>Composes a module without starting its hosted services or opening a database.</summary>
public sealed class TayOsTestHost : IAsyncDisposable
{
    private readonly HostApplicationBuilder _builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    private readonly List<OpenedUser> _users = [];
    private readonly HashSet<object> _ownedFakes = new(ReferenceEqualityComparer.Instance);
    private ServiceProvider? _root;
    private bool _disposed;

    public TayOsTestHost()
    {
        Changes = new();
        _ownedFakes.Add(Changes);
    }

    public TayOsTestHost With<TContract>(TContract fake) where TContract : class
    {
        CheckConfiguring();
        _builder.Services.AddSingleton(fake);
        if (typeof(TContract) == typeof(IOwnerChangePublisher) && fake is InMemoryOwnerChanges feed)
            Changes = feed;
        if (fake is IDisposable or IAsyncDisposable)
            _ownedFakes.Add(fake);
        return this;
    }

    public TayOsTestHost Configure(Action<ITayOsBuilder> configure)
    {
        CheckConfiguring();
        _builder.Services.TryAddSingleton<IOwnerChangePublisher>(Changes);
        _builder.Services.AddLogging().AddFeatureHostLifetime();
        configure(_builder.TayOs);
        _root = _builder.Services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        return this;
    }

    public InMemoryOwnerChanges Changes { get; private set; }

    /// <summary>The configured root services, for system work such as a schedule's <see cref="IScheduledWork"/>.</summary>
    public IServiceProvider Services
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _root ?? throw new InvalidOperationException("Configure the test host before resolving services.");
        }
    }

    public async Task<OpenedUser> OpenUserAsync(Guid? ownerId = null, Action<IFeatureCollection>? seed = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        var root = _root ?? throw new InvalidOperationException("Configure the test host before opening a user.");
        var scope = root.CreateAsyncScope();
        FeatureHostLifetime? lifetime = null;
        try
        {
            var services = scope.ServiceProvider;
            lifetime = services.GetRequiredService<FeatureHostLifetime>();
            var features = lifetime.CreateFeatures();
            var id = ownerId ?? Guid.NewGuid();
            features.Set<IUserChanges>(Changes.ForOwner(id));
            if (services.GetService<IUserData>() is { } data)
                features.Set(data);
            if (services.GetService<IUserProviders>() is { } providers)
                features.Set(providers);
            if (services.GetService<IJobQueue>() is { } queue)
                features.Set(queue);
            var user = new OpenedUser(id, features, scope, lifetime);
            seed?.Invoke(features);
            if (services.GetService<IFeatureChain<IUserFeatureContext>>() is { } chain)
                await chain.AddFeaturesAsync(new Context(user), ct);
            _users.Add(user);
            return user;
        }
        catch
        {
            try
            {
                if (lifetime is not null)
                    await lifetime.DisposeAsync();
            }
            finally
            {
                await scope.DisposeAsync();
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            await Task.WhenAll(_users.Select(user => user.DisposeAsync().AsTask()));
        }
        finally
        {
            try
            {
                if (_root is not null)
                    await _root.DisposeAsync();
            }
            finally
            {
                await Task.WhenAll(_ownedFakes.Select(DisposeFakeAsync));
            }
        }
    }

    private static async Task DisposeFakeAsync(object fake)
    {
        if (fake is IAsyncDisposable asyncDisposable)
            await asyncDisposable.DisposeAsync();
        else if (fake is IDisposable disposable)
            disposable.Dispose();
    }

    private void CheckConfiguring()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_root is not null)
            throw new InvalidOperationException("Register test doubles before configuring the test host.");
    }

    private sealed class Context(OpenedUser user) : IUserFeatureContext
    {
        public ITayOsUser Host => user;
        public IServiceProvider Services => user.Services;
        public void Watch(ChangeTopic topic) => user.Watch(topic);
    }

    public sealed class OpenedUser : IOpenTayOsUser
    {
        private readonly AsyncServiceScope _scope;
        private readonly FeatureHostLifetime _lifetime;
        private readonly HashSet<ChangeTopic> _watchedTopics = [];
        private bool _disposed;

        internal OpenedUser(Guid id, IFeatureCollection features, AsyncServiceScope scope, FeatureHostLifetime lifetime)
        {
            Id = id;
            Features = features;
            _scope = scope;
            _lifetime = lifetime;
        }

        public Guid Id { get; }
        public IFeatureCollection Features { get; }
        public IServiceProvider Services => _scope.ServiceProvider;
        public IChangeToken ChangeToken => new CompositeChangeToken([.. _watchedTopics.Select(this.Changes.Watch)]);

        internal void Watch(ChangeTopic topic) => _watchedTopics.Add(topic);

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                await _lifetime.DisposeAsync();
            }
            finally
            {
                await _scope.DisposeAsync();
            }
        }
    }
}
