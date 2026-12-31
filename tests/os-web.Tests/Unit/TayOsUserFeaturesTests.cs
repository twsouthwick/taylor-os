using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Provider.Google;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TayOsUserFeaturesTests
{
    [Fact]
    public void TayOsPropertyCachesOneBuilderWithoutRegisteringServices()
    {
        var host = NewBuilder();
        var count = host.Services.Count;
        var builder = host.TayOs;

        Assert.Same(builder, host.TayOs);
        Assert.Same(host, builder.Builder);
        Assert.NotSame(builder, NewBuilder().TayOs);
        Assert.Equal(count, host.Services.Count);
    }

    [Fact]
    public async Task UserScopeRunsTheLinksInOrderAndLetsLaterLinksOverrideAndRemoveFeatures()
    {
        var owner = Guid.NewGuid();
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures()
            .AddFeatureProvider<IUserFeatureContext, Remover>(order: 20)
            .AddFeatureProvider<IUserFeatureContext, Override>(order: 10)
            .AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();

        await using var scope = await host.Services.OpenUserAsync(owner);
        var user = scope;

        Assert.Equal(owner, user.Id);
        Assert.False(user.Features.IsReadOnly);
        Assert.Equal(new TestFeature(owner, "override of provider"), user.Features.Get<TestFeature>());
        Assert.Null(user.Features.Get<RemovedFeature>());
        Assert.Equal([nameof(Provider), nameof(Override), nameof(Remover)],
            scope.ServiceProvider.GetRequiredService<LinkLog>().Ran);

        // Features stay writable after the chain, and setting one twice replaces it rather than throwing.
        user.Features.Set(new TestFeature(owner, "later"));
        user.Features.Set(new TestFeature(owner, "latest"));
        Assert.Equal("latest", user.Features.Get<TestFeature>()!.Source);
    }

    [Fact]
    public async Task TheUnboundScopeDoesNotRegisterAUser()
    {
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var scope = host.Services.CreateAsyncScope();
        Assert.Null(scope.ServiceProvider.GetService<ITayOsUser>());
        Assert.Empty(scope.ServiceProvider.GetRequiredService<LinkLog>().Ran);
    }

    [Fact]
    public async Task OpeningAUserRunsTheChainOnce()
    {
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var scope = await host.Services.OpenUserAsync(Guid.NewGuid());
        Assert.Equal([nameof(Provider)], scope.ServiceProvider.GetRequiredService<LinkLog>().Ran);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("alias")]
    public async Task ChangesInvalidateOnlyTheAffectedOwnersUser(string? alias)
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var a = await host.Services.OpenUserAsync(alice);
        await using var b = await host.Services.OpenUserAsync(bob);
        var aliceUser = a;
        var bobUser = b;

        Assert.NotSame(aliceUser, bobUser);
        Assert.Equal(alice, aliceUser.Features.Get<TestFeature>()!.Owner);
        Assert.Equal(bob, bobUser.Features.Get<TestFeature>()!.Owner);
        var changes = host.Services.GetRequiredService<IOwnerChangePublisher>();
        var topic = new ChangeTopic("test.feature", alias);
        var aliceToken = aliceUser.ChangeToken;
        var bobToken = bobUser.ChangeToken;
        changes.Publish(alice, topic);

        Assert.True(aliceToken.HasChanged);
        Assert.False(bobToken.HasChanged);
        var nextToken = aliceUser.ChangeToken;
        Assert.False(nextToken.HasChanged);
        changes.Publish(alice, topic);
        Assert.True(nextToken.HasChanged);
    }

    [Fact]
    public async Task OpenedUsersWatchOnlyTheirOwnersChangesFromTheFirstLink()
    {
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, SeededChangesLink>(order: -10);
        using var host = builder.Build();
        var users = host.Services.GetRequiredService<TayOsUsers>();

        await using var aliceUser = await users.OpenAsync(TestUsers.Identity(alice));
        await using var bobUser = await users.OpenAsync(TestUsers.Identity(bob));
        var topic = new ChangeTopic("test.feature");
        var seeded = aliceUser.Features.Get<IChangeToken>()!;
        var aliceToken = aliceUser.Changes.Watch(topic);
        var bobToken = bobUser.Changes.Watch(topic);
        host.Services.GetRequiredService<IOwnerChangePublisher>().Publish(alice, topic);

        Assert.Equal(alice, aliceUser.Id);
        Assert.True(seeded.HasChanged);
        Assert.True(aliceToken.HasChanged);
        Assert.False(bobToken.HasChanged);
        Assert.False(bobUser.Features.Get<IChangeToken>()!.HasChanged);
    }

    [Fact]
    public async Task DisposingAnOpenedUserDisposesItsResourcesInReverseOrderBeforeItsScope()
    {
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, DisposableLink>();
        builder.Services.AddScoped<ScopedService>();
        using var host = builder.Build();

        var user = await host.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(Guid.NewGuid()));
        var resources = user.Features.Get<DisposalLog>()!;
        Assert.Empty(resources.Disposed);

        await user.DisposeAsync();
        await user.DisposeAsync();

        Assert.Equal(["second", "first", "scope"], resources.Disposed);
    }

    [Fact]
    public async Task AFailedOpenReleasesKeyedHostsBeforeItsScope()
    {
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures()
            .AddFeatureProvider<IUserFeatureContext, ChildHostLink>()
            .AddFeatureProvider<IUserFeatureContext, FailingLink>(order: 10);
        builder.Services.AddScoped<ScopedService>();
        builder.Services.AddSingleton<DisposalLog>();
        using var host = builder.Build();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await host.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(Guid.NewGuid())));

        Assert.Equal(["child", "scope"], host.Services.GetRequiredService<DisposalLog>().Disposed);
    }

    [Fact]
    public async Task DisposingAUserScopeDisposesItsOpenedUsersResources()
    {
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, DisposableLink>();
        builder.Services.AddScoped<ScopedService>();
        using var host = builder.Build();

        DisposalLog resources;
        await using (var scope = await host.Services.OpenUserAsync(Guid.NewGuid()))
        {
            resources = scope.Features.Get<DisposalLog>()!;
            Assert.Empty(resources.Disposed);
        }

        Assert.Equal(["second", "first", "scope"], resources.Disposed);
    }

    [Fact]
    public async Task ScopeLoadsEachProviderOnceAndLaterLinksSeeAndExtendTheKeyedEntries()
    {
        var builder = NewAccountBuilder();
        var work = AddAccountStore(builder, "work", Grant("b", "work"));
        var home = AddAccountStore(builder, "home", Grant("a", "home"), Grant("aa", "home"));
        AddAccountBinder(builder);
        builder.TayOs.AddFeatureProvider<IUserFeatureContext, SyntheticAccountLink>(order: 10);
        using var host = builder.Build();

        await using var scope = await host.Services.OpenUserAsync(Guid.NewGuid());
        var user = scope;

        Assert.Equal(["a", "aa", "b", "synthetic"], user.Accounts.Select(account => account.Alias));
        Assert.Same(user.Accounts[0], user.Account("a"));
        Assert.Equal("a", user.Account("synthetic")?.DisplayName);
        Assert.Equal(user.Accounts, await user.ReadAccountsAsync(default));
        foreach (var store in new[] { home, work })
        {
            await store.Received(1).LoadAllAsync(Arg.Any<CancellationToken>());
            await store.DidNotReceiveWithAnyArgs().GetGrantAsync(default!, default);
        }
    }

    [Fact]
    public async Task ScopeCanOpenWithoutAccountBindingDependenciesWhenThereAreNoReadableGrants()
    {
        var builder = NewAccountBuilder();
        AddAccountStore(builder, "home");
        using var host = builder.Build();

        await using var scope = await host.Services.OpenUserAsync(Guid.NewGuid());

        Assert.Empty(scope.Accounts);
    }

    [Fact]
    public async Task FencedBindingIgnoresStaleKeyedEntriesEvenBeforeInvalidation()
    {
        var builder = NewAccountBuilder();
        var grant = Grant("a", "home");
        var store = AddAccountStore(builder, "home", grant);
        AddAccountBinder(builder);
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(Guid.NewGuid());
        var cached = Assert.IsAssignableFrom<IConnectedAccount>(user.Account(grant.ConnectionId));

        var changed = grant with { Revision = Guid.NewGuid() };
        store.GetGrantAsync(grant.ConnectionId, Arg.Any<CancellationToken>()).Returns(changed);
        Assert.Equal((null, AccountGrantBindingStatus.RevisionChanged),
            await user.BindAccountAsync(grant.ConnectionId, grant.Revision, default));
        Assert.Equal(AccountGrantBindingStatus.Bound,
            (await user.BindAccountAsync(grant.ConnectionId, changed.Revision, default)).Status);

        store.GetGrantAsync(grant.ConnectionId, Arg.Any<CancellationToken>()).Returns((AccountGrant?)null);
        Assert.Equal((null, AccountGrantBindingStatus.GrantMissing),
            await user.BindAccountAsync(grant.ConnectionId, changed.Revision, default));
        Assert.Same(cached, user.Account(grant.ConnectionId));
    }

    [Fact]
    public async Task AccountChangesReplaceOnlyTheInvalidatedEntryAndReconcileConnections()
    {
        var owner = Guid.NewGuid();
        var builder = NewAccountBuilder();
        var edited = Grant("a", "home");
        var unchanged = Grant("b", "home");
        var overridden = Grant("c", "home");
        var store = AddAccountStore(builder, "home", edited, unchanged, overridden);
        AddAccountBinder(builder);
        builder.TayOs.AddFeatureProvider<IUserFeatureContext, SyntheticAccountLink>(order: 10);
        using var host = builder.Build();
        await using var scope = await host.Services.OpenUserAsync(owner);
        var user = scope;
        var publisher = host.Services.GetRequiredService<IOwnerChangePublisher>();
        var before = user.Account("a")!;
        var kept = user.Account("b");
        var custom = user.Account("c");
        var synthetic = user.Account("synthetic");

        var renewed = edited with { Revision = Guid.NewGuid(), DisplayName = "Updated", Access = CalendarAccountAccess.Read };
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { renewed, unchanged, overridden });
        publisher.Publish(owner, ChangeTopic.Account("a"));
        Assert.True(before.ChangeToken.HasChanged);
        Assert.False(kept!.ChangeToken.HasChanged);
        var rebound = await user.ReadAccountAsync("a", default);
        Assert.NotSame(before, rebound);
        Assert.Equal(("Updated", CalendarAccountAccess.Read), (rebound!.DisplayName, rebound.Access));
        Assert.False(rebound.ChangeToken.HasChanged);
        Assert.Equal(["a", "b", "c", "synthetic"], user.Accounts.Select(account => account.Alias));

        // A settings-only signal rebinds the account even when its grant revision doesn't change.
        publisher.Publish(owner, ChangeTopic.Account("a"));
        var settingsRebound = await user.ReadAccountAsync("a", default);
        Assert.NotSame(rebound, settingsRebound);
        Assert.Same(kept, user.Account("b"));

        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { unchanged, overridden, Grant("new", "home") });
        publisher.Publish(owner, ChangeTopic.Account("a"));
        publisher.Publish(owner, ChangeTopic.Account("c"));
        publisher.Publish(owner, ChangeTopic.Account("new"));
        Assert.Equal(["b", "c", "synthetic", "new"], (await user.ReadAccountsAsync(default)).Select(account => account.Alias));
        Assert.Null(user.Account("a"));
        Assert.Same(kept, user.Account("b"));
        Assert.Same(custom, user.Account("c"));
        Assert.Same(synthetic, user.Account("synthetic"));
    }

    [Fact]
    public async Task RefreshedAndDisconnectedAccountsReleaseTheirProviderResources()
    {
        var owner = Guid.NewGuid();
        var builder = NewAccountBuilder();
        var grant = Grant("a", "home");
        var store = AddAccountStore(builder, "home", grant);
        var log = new DisposalLog();
        builder.Services.AddSingleton(log).AddScoped<IConnectedAccountBinder, ResourceBinder>();
        using var host = builder.Build();
        await using var scope = await host.Services.OpenUserAsync(owner);
        var user = scope;
        var publisher = host.Services.GetRequiredService<IOwnerChangePublisher>();
        Assert.NotNull(user.Account("a"));
        Assert.Empty(log.Disposed);

        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { grant with { Revision = Guid.NewGuid() } });
        publisher.Publish(owner, ChangeTopic.Account("a"));
        Assert.NotNull(await user.ReadAccountAsync("a", default));
        Assert.Equal(["a:1"], log.Disposed);

        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<AccountGrant>());
        publisher.Publish(owner, ChangeTopic.Account("a"));
        Assert.Empty(await user.ReadAccountsAsync(default));
        Assert.Equal(["a:1", "a:2"], log.Disposed);
    }

    [Fact]
    public async Task UnavailableGrantsAreMarkedButNotEnumerated()
    {
        var builder = NewAccountBuilder();
        var grant = Grant("retired", "retired");
        var store = AddAccountStore(builder, "retired", grant);
        AddAccountBinder(builder);
        using var host = builder.Build();
        var owner = Guid.NewGuid();
        await using var scope = await host.Services.OpenUserAsync(owner);
        var user = scope;

        Assert.Empty(user.Accounts);
        Assert.Null(user.Account("retired"));
        Assert.True(user.IsAccountProviderUnavailable("retired"));
        Assert.False(user.IsAccountProviderUnavailable("missing"));

        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<AccountGrant>());
        host.Services.GetRequiredService<IOwnerChangePublisher>().Publish(owner, ChangeTopic.Account("retired"));
        Assert.Empty(await user.ReadAccountsAsync(default));
        Assert.False(user.IsAccountProviderUnavailable("retired"));
    }

    [Fact]
    public async Task AChangeDuringTheInitialBulkReadInvalidatesTheBoundEntry()
    {
        var builder = NewAccountBuilder();
        var grant = Grant("a", "home");
        var store = AddAccountStore(builder, "home", grant);
        AddAccountBinder(builder);
        using var host = builder.Build();
        var owner = Guid.NewGuid();
        var publisher = host.Services.GetRequiredService<IOwnerChangePublisher>();
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(
            _ => { publisher.Publish(owner, ChangeTopic.Account("a")); return new[] { grant }; },
            _ => new[] { grant with { DisplayName = "New name" } });

        await using var scope = await host.Services.OpenUserAsync(owner);
        var user = scope;

        Assert.True(user.Account("a")!.ChangeToken.HasChanged);
        Assert.Equal("New name", (await user.ReadAccountAsync("a", default))?.DisplayName);
    }

    [Fact]
    public async Task EachOpenedUserGetsItsOwnAccountStoresBeforeOwnerLinksRun()
    {
        var builder = NewBuilder();
        builder.Services.AddLogging()
            .AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(
                new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider())
            .AddSingleton(Substitute.For<IJobLifecycleStore>());
        builder.TayOs.AddGoogle().AddUserFeatures().AddFeatureProvider<IUserFeatureContext, StoreReader>();
        using var host = builder.Build();
        var users = host.Services.GetRequiredService<TayOsUsers>();
        await using var alice = await users.OpenAsync(TestUsers.Identity(Guid.NewGuid()));
        await using var bob = await users.OpenAsync(TestUsers.Identity(Guid.NewGuid()));

        var store = alice.AccountStore(ConnectedAccountProviders.Google);
        Assert.Same(store, alice.Features.Get<StoreReader.Seen>()?.Store);
        Assert.Same(store, alice.AccountStore(ConnectedAccountProviders.Google));
        Assert.NotSame(store, bob.AccountStore(ConnectedAccountProviders.Google));
        Assert.Throws<InvalidOperationException>(() => alice.AccountStore("unregistered"));
        Assert.Throws<InvalidOperationException>(() => alice.CredentialAccountStore(ConnectedAccountProviders.Google));
    }

    [Fact]
    public async Task AnUnreadableGrantStaysKeyedWithoutProviderFeaturesAndRequiresReconnectForWork()
    {
        // Arrange
        var builder = NewAccountBuilder();
        var grant = AccountGrant.Unreadable("saved", "home", Guid.NewGuid(), MailAccountAccess.Read, "Saved account");
        var store = AddAccountStore(builder, "home", grant);
        store.GetGrantAsync(grant.ConnectionId, Arg.Any<CancellationToken>()).Returns(grant);
        var clients = Substitute.For<IAccountBindingClients>();
        builder.Services.AddSingleton(clients);
        builder.Services.AddSingleton<ConnectedAccountScopes>();
        using var host = builder.Build();

        // Act
        await using var user = await host.Services.OpenUserAsync(Guid.NewGuid());

        // Assert
        var account = Assert.Single(user.Accounts);
        Assert.Same(account, user.Account(grant.ConnectionId));
        Assert.Equal("Saved account", account.DisplayName);
        Assert.Equal(MailAccountAccess.Read, account.Features.Get<AccountGrantUnreadable>()?.PreviousAccess);
        Assert.Equal(ConnectedAccountAccess.None, account.Access);
        Assert.Null(account.Conversations);
        Assert.False(user.IsAccountProviderUnavailable(grant.ConnectionId));
        Assert.Empty(clients.ReceivedCalls());
        Assert.Equal((null, AccountGrantBindingStatus.ReconnectRequired),
            await user.BindAccountAsync(grant.ConnectionId, grant.Revision, default));
        Assert.Equal((null, AccountGrantBindingStatus.RevisionChanged),
            await user.BindAccountAsync(grant.ConnectionId, Guid.NewGuid(), default));
    }

    [Fact]
    public async Task AnUnreadableGrantKeepsItsProvidersMaximumCacheAgeForRetention()
    {
        // Arrange
        var builder = NewAccountBuilder();
        var grant = AccountGrant.Unreadable("saved", "home", Guid.NewGuid(), MailAccountAccess.Read, "Saved account");
        AddAccountStore(builder, "home", grant);
        builder.Services.AddSingleton(Substitute.For<IAccountBindingClients>());
        builder.Services.AddSingleton<ConnectedAccountScopes>();
        builder.TayOs.AddAccountDataUse("home", new(ModelUse.Never, TimeSpan.FromHours(1)));
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(Guid.NewGuid());
        var now = DateTimeOffset.UnixEpoch.AddDays(1);

        // Act
        var cutoff = await user.ReadCacheCutoffAsync(grant.ConnectionId, now, default);

        // Assert
        Assert.Equal(now.AddHours(-1), cutoff);
    }

    private sealed class StoreReader : IFeatureProvider<IUserFeatureContext>
    {
        public sealed record Seen(IProviderAccountStore Store);

        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set(new Seen(context.Host.AccountStore(ConnectedAccountProviders.Google)));
            return next();
        }
    }

    private static IProviderAccountStore AddAccountStore(HostApplicationBuilder builder, string provider, params AccountGrant[] grants)
    {
        var store = Substitute.For<IProviderAccountStore>();
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(grants);
        var kind = new AccountProviderKind(provider, provider);
        builder.Services.AddSingleton(new AccountProviderDefinition(kind, _ => AccountProviderConfiguration.NotConfigured(kind)));
        builder.TayOs.UseAccountStores((_, key) => key == provider ? store : null);
        return store;
    }

    private static void AddAccountBinder(HostApplicationBuilder builder)
    {
        var binder = Substitute.For<IConnectedAccountBinder>();
        binder.BindAsync(Arg.Any<ITayOsUser>(), Arg.Any<AccountGrant>(), Arg.Any<IChangeToken>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var grant = call.Arg<AccountGrant>();
                return grant.Provider == "retired" ? null : new ConnectedAccount(grant.ConnectionId,
                    new(grant.Provider, grant.Provider), grant.DisplayName!, new FeatureCollection
                    {
                        [typeof(AccountAccess)] = new AccountAccess(grant.Access)
                    }, call.Arg<IChangeToken>());
            });
        builder.Services.AddSingleton(binder);
    }

    private static AccountGrant Grant(string alias, string provider) =>
        new(alias, provider, "synthetic-subject", Guid.NewGuid(), new("synthetic", "synthetic-refresh", DateTimeOffset.MaxValue, "test"), [],
            MailAccountAccess.Read, alias);

    private static HostApplicationBuilder NewAccountBuilder()
    {
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddAccountFeatures().AddAccountBindingClients();
        return builder;
    }

    private static HostApplicationBuilder NewBuilder()
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddTaylorOsExecutionScopes();
        builder.Services.AddOwnerChanges();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        builder.Services.AddScoped<LinkLog>();
        return builder;
    }

    private sealed record TestFeature(Guid Owner, string Source);

    private sealed record RemovedFeature;

    private sealed class LinkLog
    {
        public List<string> Ran { get; } = [];
    }

    private sealed class Provider : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Services.GetRequiredService<LinkLog>().Ran.Add(nameof(Provider));
            context.Watch(new("test.feature"));
            context.Host.Features.Set(new TestFeature(context.Host.Id, "provider"));
            context.Host.Features.Set(new RemovedFeature());
            return next();
        }
    }

    private sealed class Override : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await Task.Yield();
            context.Services.GetRequiredService<LinkLog>().Ran.Add(nameof(Override));
            var earlier = context.Host.Features.Get<TestFeature>()!;
            context.Host.Features.Set(earlier with { Source = $"override of {earlier.Source}" });
            await next();
        }
    }

    private sealed class Remover : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Services.GetRequiredService<LinkLog>().Ran.Add(nameof(Remover));
            context.Host.Features.Set<RemovedFeature>(null);
            return next();
        }
    }

    private sealed class SeededChangesLink : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set(context.Host.Changes.Watch(new("test.feature")));
            return next();
        }
    }

    private sealed class DisposalLog
    {
        public List<string> Disposed { get; } = [];
    }

    private sealed class ScopedService : IAsyncDisposable
    {
        public DisposalLog? Log { get; set; }

        public ValueTask DisposeAsync()
        {
            Log?.Disposed.Add("scope");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DisposableLink : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var log = new DisposalLog();
            context.Host.Features.Set(log);
            context.Services.GetRequiredService<ScopedService>().Log = log;
            context.RegisterForDispose(new Resource(log, "first"));
            context.RegisterForDispose(new Resource(log, "second"));
            return next();
        }
    }

    private sealed class ChildHostLink : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var log = context.Services.GetRequiredService<DisposalLog>();
            context.Services.GetRequiredService<ScopedService>().Log = log;
            IFeatureContext<ChildHost> child = new ChildContext(
                new ChildHost(context.Services.GetRequiredService<FeatureHostLifetime>().CreateFeatures()), context.Services);
            child.RegisterForDispose(new Resource(log, "child"));
            return next();
        }
    }

    private sealed class FailingLink : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct) =>
            throw new InvalidOperationException("Synthetic link failure.");
    }

    private sealed record ChildHost(IFeatureCollection Features) : IFeatureHost
    {
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed record ChildContext(ChildHost Host, IServiceProvider Services) : IFeatureContext<ChildHost>;

    /// <summary>Binds each grant to a host that owns one provider resource, as a provider's HTTP client would be.</summary>
    private sealed class ResourceBinder(FeatureHostLifetime lifetime, IServiceProvider services, DisposalLog log) : IConnectedAccountBinder
    {
        private int _bound;

        public Task<IConnectedAccount?> BindAsync(AccountGrant grant, CancellationToken ct) => throw new NotSupportedException();

        public Task<IConnectedAccount?> BindAsync(AccountGrant grant, IChangeToken changed, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IConnectedAccount?> BindAsync(ITayOsUser user, AccountGrant grant, IChangeToken changed, CancellationToken ct)
        {
            var account = new ConnectedAccount(grant.ConnectionId, new(grant.Provider, grant.Provider), grant.DisplayName!,
                lifetime.CreateFeatures(), changed);
            IFeatureContext<IConnectedAccount> context = new Context(account, services);
            context.RegisterForDispose(new Resource(log, $"{grant.ConnectionId}:{++_bound}"));
            return Task.FromResult<IConnectedAccount?>(account);
        }

        private sealed record Context(IConnectedAccount Host, IServiceProvider Services) : IFeatureContext<IConnectedAccount>;
    }

    private sealed class Resource(DisposalLog log, string name) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            log.Disposed.Add(name);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SyntheticAccountLink : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var user = context.Host;
            var synthetic = new ConnectedAccount("synthetic", new("fake", "Fake"),
                user.Account("a")?.DisplayName ?? "", new FeatureCollection(), NullChangeToken.Singleton);
            user.Features.AddKeyed<IConnectedAccount>(synthetic.Alias, synthetic);
            if (user.Account("c") is ConnectedAccount existing)
                user.Features.SetKeyed<IConnectedAccount>("c", existing with { DisplayName = "Custom", Features = new FeatureCollection() });
            return next();
        }
    }
}
