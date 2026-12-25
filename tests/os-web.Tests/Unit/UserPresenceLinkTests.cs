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
        var link = new TestLink(services);
        var context = new Context(TestUsers.Features(Guid.NewGuid()), services);

        await link.AddFeaturesAsync(context, default);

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
        var link = new TestLink(services) { Has = true };
        var context = new Context(TestUsers.Features(Guid.NewGuid()), services);
        await link.AddFeaturesAsync(context, default);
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

    private sealed class Marker;

    private sealed class TestLink(IServiceProvider services) : UserPresenceLink<Marker>(services)
    {
        public static readonly Marker Instance = new();
        public bool Has { get; set; }
        public Exception? Failure { get; set; }
        public int Reads { get; private set; }

        protected override IReadOnlyList<ChangeTopic> Topics => [ChangeTopic.Jobs, ChangeTopic.AgentSchedules];
        protected override Marker Marker => Instance;

        protected override Task<bool> HasAsync(IServiceProvider services, CancellationToken ct)
        {
            Reads++;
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
