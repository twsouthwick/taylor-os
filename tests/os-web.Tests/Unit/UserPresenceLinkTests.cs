using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class UserPresenceLinkTests
{
    [Fact]
    public async Task ReadsOnFirstRefreshAndAgainOnlyAfterAWatchedTopicChanges()
    {
        var changes = new Changes();
        using var services = new ServiceCollection().AddSingleton<IOwnerChanges>(changes).BuildServiceProvider();
        var link = new TestLink();
        var context = new Context(TestUsers.Features(Guid.NewGuid()), services);

        await link.AddFeaturesAsync(context, () => ValueTask.CompletedTask, default);

        Assert.Equal([ChangeTopic.Jobs, ChangeTopic.AgentSchedules], context.Watched);
        Assert.Equal(0, link.Reads);
        Assert.Null(context.Host.Features.Get<Marker>());

        link.Has = true;
        await context.Host.ReadPresenceAsync<Marker>(default);
        Assert.Same(TestLink.Instance, context.Host.Features.Get<Marker>());

        link.Has = false;
        await context.Host.ReadPresenceAsync<Marker>(default);
        Assert.Equal(1, link.Reads);
        Assert.NotNull(context.Host.Features.Get<Marker>());

        changes.Fire(ChangeTopic.AgentSchedules);
        await context.Host.ReadPresenceAsync<Marker>(default);
        Assert.Equal(2, link.Reads);
        Assert.Null(context.Host.Features.Get<Marker>());
    }

    [Fact]
    public async Task AFailedReadKeepsThePreviousMarkerAndRetries()
    {
        var changes = new Changes();
        using var services = new ServiceCollection().AddSingleton<IOwnerChanges>(changes).BuildServiceProvider();
        var link = new TestLink { Has = true };
        var context = new Context(TestUsers.Features(Guid.NewGuid()), services);
        await link.AddFeaturesAsync(context, () => ValueTask.CompletedTask, default);
        await context.Host.ReadPresenceAsync<Marker>(default);

        changes.Fire(ChangeTopic.Jobs);
        link.Failure = new TimeoutException();
        await Assert.ThrowsAsync<TimeoutException>(() => context.Host.ReadPresenceAsync<Marker>(default));
        Assert.NotNull(context.Host.Features.Get<Marker>());

        link.Failure = null;
        link.Has = false;
        await context.Host.ReadPresenceAsync<Marker>(default);
        Assert.Null(context.Host.Features.Get<Marker>());
    }

    [Fact]
    public async Task SingletonPresenceLinkKeepsEachUsersScopeForRefresh()
    {
        using var root = new ServiceCollection().AddScoped<IOwnerChanges, Changes>().BuildServiceProvider(validateScopes: true);
        using var first = root.CreateScope();
        using var second = root.CreateScope();
        var link = new TestLink();
        var firstContext = new Context(TestUsers.Features(Guid.NewGuid()), first.ServiceProvider);
        var secondContext = new Context(TestUsers.Features(Guid.NewGuid()), second.ServiceProvider);

        await link.AddFeaturesAsync(firstContext, () => ValueTask.CompletedTask, default);
        await link.AddFeaturesAsync(secondContext, () => ValueTask.CompletedTask, default);
        await firstContext.Host.ReadPresenceAsync<Marker>(default);
        await secondContext.Host.ReadPresenceAsync<Marker>(default);
        ((Changes)first.ServiceProvider.GetRequiredService<IOwnerChanges>()).Fire(ChangeTopic.Jobs);
        await secondContext.Host.ReadPresenceAsync<Marker>(default);
        await firstContext.Host.ReadPresenceAsync<Marker>(default);

        Assert.Equal([first.ServiceProvider, second.ServiceProvider, first.ServiceProvider], link.ReadScopes);
    }

    private sealed class Marker;

    private sealed class TestLink : UserPresenceLink<Marker>
    {
        public static readonly Marker Instance = new();
        public bool Has { get; set; }
        public Exception? Failure { get; set; }
        public List<IServiceProvider> ReadScopes { get; } = [];
        public int Reads => ReadScopes.Count;

        protected override IReadOnlyList<ChangeTopic> Topics => [ChangeTopic.Jobs, ChangeTopic.AgentSchedules];
        protected override Marker Marker => Instance;

        protected override Task<bool> HasAsync(IServiceProvider services, CancellationToken ct)
        {
            ReadScopes.Add(services);
            return Failure is { } failure ? Task.FromException<bool>(failure) : Task.FromResult(Has);
        }
    }

    private sealed class Context(ITayOsUser host, IServiceProvider services) : IUserFeatureContext
    {
        public List<ChangeTopic> Watched { get; } = [];
        public ITayOsUser Host => host;
        public IServiceProvider Services => services;
        public void Watch(ChangeTopic topic) => Watched.Add(topic);
    }

    private sealed class Changes : IOwnerChanges
    {
        private readonly Dictionary<ChangeTopic, CancellationTokenSource> _sources = [];

        public IChangeToken Watch(ChangeTopic topic)
        {
            if (!_sources.TryGetValue(topic, out var source) || source.IsCancellationRequested)
                _sources[topic] = source = new();
            return new CancellationChangeToken(source.Token);
        }

        public void Fire(ChangeTopic topic)
        {
            if (_sources.Remove(topic, out var source))
                source.Cancel();
        }
    }
}
