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
    public async Task TheLinkWatchesPresenceTopicsWithoutReadingUntilRefresh()
    {
        // Arrange
        var changes = new Changes();
        using var services = new ServiceCollection().BuildServiceProvider();
        var link = new TestLink();
        var context = new Context(User(changes), services);

        // Act
        await link.AddFeaturesAsync(context, () => ValueTask.CompletedTask, default);

        // Assert
        Assert.Equal([ChangeTopic.Jobs, ChangeTopic.AgentSchedules], context.Watched);
        Assert.Equal(0, link.Reads);
        Assert.Null(context.Host.Features.Get<Marker>());
    }

    [Fact]
    public async Task TheFirstRefreshReadsAndPublishesTheMarker()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var link = new TestLink { Has = true };
        var context = new Context(User(new Changes()), services);
        await link.AddFeaturesAsync(context, () => ValueTask.CompletedTask, default);

        // Act
        await context.Host.ReadPresenceAsync<Marker>(default);

        // Assert
        Assert.Equal(1, link.Reads);
        Assert.Same(TestLink.Instance, context.Host.Features.Get<Marker>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExistingMarkerIsReadAgainOnlyAfterAWatchedTopicChanges(bool changed)
    {
        // Arrange
        var changes = new Changes();
        using var services = new ServiceCollection().BuildServiceProvider();
        var link = new TestLink { Has = true };
        var context = new Context(User(changes), services);
        await link.AddFeaturesAsync(context, () => ValueTask.CompletedTask, default);
        await context.Host.ReadPresenceAsync<Marker>(default);
        link.Has = false;
        if (changed)
            changes.Fire(ChangeTopic.AgentSchedules);

        // Act
        await context.Host.ReadPresenceAsync<Marker>(default);

        // Assert
        Assert.Equal(changed ? 2 : 1, link.Reads);
        Assert.Same(changed ? null : TestLink.Instance, context.Host.Features.Get<Marker>());
    }

    [Fact]
    public async Task AFailedReadKeepsThePreviousMarker()
    {
        // Arrange
        var changes = new Changes();
        using var services = new ServiceCollection().BuildServiceProvider();
        var link = new TestLink { Has = true };
        var context = new Context(User(changes), services);
        await link.AddFeaturesAsync(context, () => ValueTask.CompletedTask, default);
        await context.Host.ReadPresenceAsync<Marker>(default);

        changes.Fire(ChangeTopic.Jobs);
        link.Failure = new TimeoutException();

        // Act
        var error = await Record.ExceptionAsync(() => context.Host.ReadPresenceAsync<Marker>(default));

        // Assert
        Assert.IsType<TimeoutException>(error);
        Assert.NotNull(context.Host.Features.Get<Marker>());
    }

    [Fact]
    public async Task TheNextRefreshRetriesAFailedPresenceRead()
    {
        // Arrange
        var changes = new Changes();
        using var services = new ServiceCollection().BuildServiceProvider();
        var link = new TestLink { Has = true };
        var context = new Context(User(changes), services);
        await link.AddFeaturesAsync(context, () => ValueTask.CompletedTask, default);
        await context.Host.ReadPresenceAsync<Marker>(default);
        changes.Fire(ChangeTopic.Jobs);
        link.Failure = new TimeoutException();
        await Record.ExceptionAsync(() => context.Host.ReadPresenceAsync<Marker>(default));
        link.Failure = null;
        link.Has = false;

        // Act
        await context.Host.ReadPresenceAsync<Marker>(default);

        // Assert
        Assert.Equal(3, link.Reads);
        Assert.Null(context.Host.Features.Get<Marker>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingletonPresenceLinkRefreshesOnlyTheChangedUsersScope(bool refreshChangedUser)
    {
        // Arrange
        using var root = new ServiceCollection().BuildServiceProvider(validateScopes: true);
        using var first = root.CreateScope();
        using var second = root.CreateScope();
        var link = new TestLink();
        var firstChanges = new Changes();
        var firstContext = new Context(User(firstChanges), first.ServiceProvider);
        var secondContext = new Context(User(new Changes()), second.ServiceProvider);

        await link.AddFeaturesAsync(firstContext, () => ValueTask.CompletedTask, default);
        await link.AddFeaturesAsync(secondContext, () => ValueTask.CompletedTask, default);
        await firstContext.Host.ReadPresenceAsync<Marker>(default);
        await secondContext.Host.ReadPresenceAsync<Marker>(default);
        firstChanges.Fire(ChangeTopic.Jobs);
        var context = refreshChangedUser ? firstContext : secondContext;

        // Act
        await context.Host.ReadPresenceAsync<Marker>(default);

        // Assert
        IServiceProvider[] expected = refreshChangedUser
            ? [first.ServiceProvider, second.ServiceProvider, first.ServiceProvider]
            : [first.ServiceProvider, second.ServiceProvider];
        Assert.Equal(expected, link.ReadScopes);
    }

    private static ITayOsUser User(Changes changes)
    {
        var user = TestUsers.Features(Guid.NewGuid());
        user.Features.Set<IUserChanges>(changes);
        return user;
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

    private sealed class Changes : IUserChanges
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
