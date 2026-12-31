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
        // Arrange
        var host = NewBuilder();
        var count = host.Services.Count;
        var builder = host.TayOs;
        var otherBuilder = NewBuilder().TayOs;

        // Act
        var cached = host.TayOs;

        // Assert
        Assert.Same(builder, cached);
        Assert.Same(host, builder.Builder);
        Assert.NotSame(builder, otherBuilder);
        Assert.Equal(count, host.Services.Count);
    }

    [Fact]
    public async Task UserScopeRunsTheLinksInOrderAndLetsLaterLinksOverrideAndRemoveFeatures()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures()
            .AddFeatureProvider<IUserFeatureContext, Remover>(order: 20)
            .AddFeatureProvider<IUserFeatureContext, Override>(order: 10)
            .AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();

        // Act
        await using var user = await host.Services.OpenUserAsync(owner);

        // Assert
        Assert.Equal(owner, user.Id);
        Assert.False(user.Features.IsReadOnly);
        Assert.Equal(new TestFeature(owner, "override of provider"), user.Features.Get<TestFeature>());
        Assert.Null(user.Features.Get<RemovedFeature>());
        Assert.Equal([nameof(Provider), nameof(Override), nameof(Remover)],
            user.ServiceProvider.GetRequiredService<LinkLog>().Ran);
    }

    [Fact]
    public async Task OpenedUsersCanReplaceFeaturesAfterTheChainCompletes()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(owner);
        user.Features.Set(new TestFeature(owner, "later"));

        // Act
        user.Features.Set(new TestFeature(owner, "latest"));

        // Assert
        Assert.Equal("latest", user.Features.Get<TestFeature>()!.Source);
    }

    [Fact]
    public async Task TheUnboundScopeDoesNotRegisterAUser()
    {
        // Arrange
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var scope = host.Services.CreateAsyncScope();

        // Act
        var user = scope.ServiceProvider.GetService<ITayOsUser>();

        // Assert
        Assert.Null(user);
        Assert.Empty(scope.ServiceProvider.GetRequiredService<LinkLog>().Ran);
    }

    [Fact]
    public async Task OpeningAUserRunsTheChainOnce()
    {
        // Arrange
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();

        // Act
        await using var scope = await host.Services.OpenUserAsync(Guid.NewGuid());

        // Assert
        Assert.Equal([nameof(Provider)], scope.ServiceProvider.GetRequiredService<LinkLog>().Ran);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("alias")]
    public async Task ChangesInvalidateOnlyTheAffectedOwnersUser(string? alias)
    {
        // Arrange
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var aliceUser = await host.Services.OpenUserAsync(alice);
        await using var bobUser = await host.Services.OpenUserAsync(bob);
        var changes = host.Services.GetRequiredService<IOwnerChangePublisher>();
        var topic = new ChangeTopic("test.feature", alias);
        var aliceToken = aliceUser.ChangeToken;
        var bobToken = bobUser.ChangeToken;
        // Act
        changes.Publish(alice, topic);

        // Assert
        Assert.NotSame(aliceUser, bobUser);
        Assert.Equal(alice, aliceUser.Features.Get<TestFeature>()!.Owner);
        Assert.Equal(bob, bobUser.Features.Get<TestFeature>()!.Owner);
        Assert.True(aliceToken.HasChanged);
        Assert.False(bobToken.HasChanged);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("alias")]
    public async Task AReplacementUserTokenWatchesForTheNextChange(string? alias)
    {
        // Arrange
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        var owner = Guid.NewGuid();
        await using var user = await host.Services.OpenUserAsync(owner);
        var changes = host.Services.GetRequiredService<IOwnerChangePublisher>();
        var topic = new ChangeTopic("test.feature", alias);
        var firstToken = user.ChangeToken;
        changes.Publish(owner, topic);
        var nextToken = user.ChangeToken;
        var nextTokenAlreadyChanged = nextToken.HasChanged;

        // Act
        changes.Publish(owner, topic);

        // Assert
        Assert.True(firstToken.HasChanged);
        Assert.False(nextTokenAlreadyChanged);
        Assert.True(nextToken.HasChanged);
    }

    [Fact]
    public async Task OpenedUsersWatchOnlyTheirOwnersChangesFromTheFirstLink()
    {
        // Arrange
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
        var publisher = host.Services.GetRequiredService<IOwnerChangePublisher>();

        // Act
        publisher.Publish(alice, topic);

        // Assert
        Assert.Equal(alice, aliceUser.Id);
        Assert.True(seeded.HasChanged);
        Assert.True(aliceToken.HasChanged);
        Assert.False(bobToken.HasChanged);
        Assert.False(bobUser.Features.Get<IChangeToken>()!.HasChanged);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposingAnOpenedUserDisposesItsResourcesOnceInReverseOrderBeforeItsScope(bool alreadyDisposed)
    {
        // Arrange
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, DisposableLink>();
        builder.Services.AddScoped<ScopedService>();
        using var host = builder.Build();

        var user = await host.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(Guid.NewGuid()));
        var resources = user.Features.Get<DisposalLog>()!;
        var before = resources.Disposed.ToArray();
        if (alreadyDisposed)
            await user.DisposeAsync();

        // Act
        await user.DisposeAsync();

        // Assert
        Assert.Empty(before);
        Assert.Equal(["second", "first", "scope"], resources.Disposed);
    }

    [Fact]
    public async Task AFailedOpenReleasesKeyedHostsBeforeItsScope()
    {
        // Arrange
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures()
            .AddFeatureProvider<IUserFeatureContext, ChildHostLink>()
            .AddFeatureProvider<IUserFeatureContext, FailingLink>(order: 10);
        builder.Services.AddScoped<ScopedService>();
        builder.Services.AddSingleton<DisposalLog>();
        using var host = builder.Build();
        var users = host.Services.GetRequiredService<TayOsUsers>();
        var identity = TestUsers.Identity(Guid.NewGuid());

        // Act
        var error = await Record.ExceptionAsync(async () => { await users.OpenAsync(identity); });

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(["child", "scope"], host.Services.GetRequiredService<DisposalLog>().Disposed);
    }

    [Fact]
    public async Task DisposingAUserScopeDisposesItsOpenedUsersResources()
    {
        // Arrange
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, DisposableLink>();
        builder.Services.AddScoped<ScopedService>();
        using var host = builder.Build();

        var scope = await host.Services.OpenUserAsync(Guid.NewGuid());
        var resources = scope.Features.Get<DisposalLog>()!;
        var before = resources.Disposed.ToArray();

        // Act
        await scope.DisposeAsync();

        // Assert
        Assert.Empty(before);
        Assert.Equal(["second", "first", "scope"], resources.Disposed);
    }

    [Fact]
    public async Task ScopeLoadsEachProviderOnceAndLaterLinksSeeAndExtendTheKeyedEntries()
    {
        // Arrange
        var builder = NewAccountBuilder();
        var work = AddAccountStore(builder, "work", Grant("b", "work"));
        var home = AddAccountStore(builder, "home", Grant("a", "home"), Grant("aa", "home"));
        AddAccountBinder(builder);
        builder.TayOs.AddFeatureProvider<IUserFeatureContext, SyntheticAccountLink>(order: 10);
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(Guid.NewGuid());
        var initial = user.Accounts;
        var first = user.Account("a");
        var synthetic = user.Account("synthetic");

        // Act
        var current = await user.ReadAccountsAsync(default);

        // Assert
        Assert.Equal(["a", "aa", "b", "synthetic"], initial.Select(account => account.Alias));
        Assert.Same(initial[0], first);
        Assert.Equal("a", synthetic?.DisplayName);
        Assert.Equal(initial, current);
        foreach (var store in new[] { home, work })
        {
            await store.Received(1).LoadAllAsync(Arg.Any<CancellationToken>());
            await store.DidNotReceiveWithAnyArgs().GetGrantAsync(default!, default);
        }
    }

    [Fact]
    public async Task ScopeCanOpenWithoutAccountBindingDependenciesWhenThereAreNoReadableGrants()
    {
        // Arrange
        var builder = NewAccountBuilder();
        AddAccountStore(builder, "home");
        using var host = builder.Build();

        // Act
        await using var scope = await host.Services.OpenUserAsync(Guid.NewGuid());

        // Assert
        Assert.Empty(scope.Accounts);
    }

    [Theory]
    [InlineData(AccountGrantBindingStatus.RevisionChanged)]
    [InlineData(AccountGrantBindingStatus.Bound)]
    [InlineData(AccountGrantBindingStatus.GrantMissing)]
    public async Task FencedBindingIgnoresStaleKeyedEntriesEvenBeforeInvalidation(AccountGrantBindingStatus expected)
    {
        // Arrange
        var builder = NewAccountBuilder();
        var grant = Grant("a", "home");
        var store = AddAccountStore(builder, "home", grant);
        AddAccountBinder(builder);
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(Guid.NewGuid());
        var cached = user.Account(grant.ConnectionId);

        var changed = grant with { Revision = Guid.NewGuid() };
        store.GetGrantAsync(grant.ConnectionId, Arg.Any<CancellationToken>())
            .Returns(expected == AccountGrantBindingStatus.GrantMissing ? null : changed);
        var revision = expected == AccountGrantBindingStatus.RevisionChanged ? grant.Revision : changed.Revision;

        // Act
        var (bound, status) = await user.BindAccountAsync(grant.ConnectionId, revision, default);

        // Assert
        Assert.Equal(expected, status);
        if (expected == AccountGrantBindingStatus.Bound)
            Assert.NotNull(bound);
        else
            Assert.Null(bound);
        Assert.NotNull(cached);
        Assert.Same(cached, user.Account(grant.ConnectionId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccountChangesReplaceOnlyTheInvalidatedEntry(bool revisionChanges)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var builder = NewAccountBuilder();
        var edited = Grant("a", "home");
        var unchanged = Grant("b", "home");
        var overridden = Grant("c", "home");
        var store = AddAccountStore(builder, "home", edited, unchanged, overridden);
        AddAccountBinder(builder);
        builder.TayOs.AddFeatureProvider<IUserFeatureContext, SyntheticAccountLink>(order: 10);
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(owner);
        var publisher = host.Services.GetRequiredService<IOwnerChangePublisher>();
        var before = user.Account("a")!;
        var kept = user.Account("b");

        var renewed = edited with { Revision = Guid.NewGuid(), DisplayName = "Updated", Access = CalendarAccountAccess.Read };
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { renewed, unchanged, overridden });
        if (!revisionChanges)
        {
            publisher.Publish(owner, ChangeTopic.Account("a"));
            before = (await user.ReadAccountAsync("a", default))!;
        }
        publisher.Publish(owner, ChangeTopic.Account("a"));
        var (editedTokenChanged, keptTokenChanged) = (before.ChangeToken.HasChanged, kept!.ChangeToken.HasChanged);

        // Act
        var rebound = await user.ReadAccountAsync("a", default);

        // Assert
        Assert.True(editedTokenChanged);
        Assert.False(keptTokenChanged);
        Assert.NotNull(rebound);
        Assert.NotSame(before, rebound);
        Assert.Equal((renewed.DisplayName, renewed.Access), (rebound.DisplayName, rebound.Access));
        Assert.False(rebound.ChangeToken.HasChanged);
        Assert.Equal(["a", "b", "c", "synthetic"], user.Accounts.Select(account => account.Alias));
        Assert.Same(kept, user.Account("b"));
    }

    [Fact]
    public async Task AccountChangesReconcileConnectionsAndKeepCustomEntries()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var builder = NewAccountBuilder();
        var unchanged = Grant("b", "home");
        var overridden = Grant("c", "home");
        var store = AddAccountStore(builder, "home", Grant("a", "home"), unchanged, overridden);
        AddAccountBinder(builder);
        builder.TayOs.AddFeatureProvider<IUserFeatureContext, SyntheticAccountLink>(order: 10);
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(owner);
        var publisher = host.Services.GetRequiredService<IOwnerChangePublisher>();
        var kept = user.Account("b");
        var custom = user.Account("c");
        var synthetic = user.Account("synthetic");
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { unchanged, overridden, Grant("new", "home") });
        publisher.Publish(owner, ChangeTopic.Account("a"));
        publisher.Publish(owner, ChangeTopic.Account("c"));
        publisher.Publish(owner, ChangeTopic.Account("new"));

        // Act
        var accounts = await user.ReadAccountsAsync(default);

        // Assert
        Assert.Equal(["b", "c", "synthetic", "new"], accounts.Select(account => account.Alias));
        Assert.Null(user.Account("a"));
        Assert.Same(kept, user.Account("b"));
        Assert.Same(custom, user.Account("c"));
        Assert.Same(synthetic, user.Account("synthetic"));
    }

    [Fact]
    public async Task RefreshingAnAccountReleasesItsPreviousProviderResources()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var builder = NewAccountBuilder();
        var grant = Grant("a", "home");
        var store = AddAccountStore(builder, "home", grant);
        var log = new DisposalLog();
        builder.Services.AddSingleton(log).AddScoped<IConnectedAccountBinder, ResourceBinder>();
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(owner);
        var publisher = host.Services.GetRequiredService<IOwnerChangePublisher>();
        var before = user.Account("a");
        var disposedBeforeRefresh = log.Disposed.ToArray();
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { grant with { Revision = Guid.NewGuid() } });
        publisher.Publish(owner, ChangeTopic.Account("a"));

        // Act
        var account = await user.ReadAccountAsync("a", default);

        // Assert
        Assert.NotNull(before);
        Assert.Empty(disposedBeforeRefresh);
        Assert.NotNull(account);
        Assert.Equal(["a:1"], log.Disposed);
    }

    [Fact]
    public async Task DisconnectingARefreshedAccountReleasesItsCurrentProviderResources()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var builder = NewAccountBuilder();
        var grant = Grant("a", "home");
        var store = AddAccountStore(builder, "home", grant);
        var log = new DisposalLog();
        builder.Services.AddSingleton(log).AddScoped<IConnectedAccountBinder, ResourceBinder>();
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(owner);
        var publisher = host.Services.GetRequiredService<IOwnerChangePublisher>();
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { grant with { Revision = Guid.NewGuid() } });
        publisher.Publish(owner, ChangeTopic.Account("a"));
        await user.ReadAccountAsync("a", default);
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<AccountGrant>());
        publisher.Publish(owner, ChangeTopic.Account("a"));

        // Act
        var accounts = await user.ReadAccountsAsync(default);

        // Assert
        Assert.Empty(accounts);
        Assert.Equal(["a:1", "a:2"], log.Disposed);
    }

    [Fact]
    public async Task UnavailableGrantsAreMarkedButNotEnumerated()
    {
        // Arrange
        var builder = NewAccountBuilder();
        var grant = Grant("retired", "retired");
        AddAccountStore(builder, "retired", grant);
        AddAccountBinder(builder);
        using var host = builder.Build();

        // Act
        await using var user = await host.Services.OpenUserAsync(Guid.NewGuid());

        // Assert
        Assert.Empty(user.Accounts);
        Assert.Null(user.Account("retired"));
        Assert.True(user.IsAccountProviderUnavailable("retired"));
        Assert.False(user.IsAccountProviderUnavailable("missing"));
    }

    [Fact]
    public async Task DisconnectingAnUnavailableGrantClearsItsMarker()
    {
        // Arrange
        var builder = NewAccountBuilder();
        var store = AddAccountStore(builder, "retired", Grant("retired", "retired"));
        AddAccountBinder(builder);
        using var host = builder.Build();
        var owner = Guid.NewGuid();
        await using var user = await host.Services.OpenUserAsync(owner);
        var wasUnavailable = user.IsAccountProviderUnavailable("retired");
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<AccountGrant>());
        host.Services.GetRequiredService<IOwnerChangePublisher>().Publish(owner, ChangeTopic.Account("retired"));

        // Act
        var accounts = await user.ReadAccountsAsync(default);

        // Assert
        Assert.True(wasUnavailable);
        Assert.Empty(accounts);
        Assert.False(user.IsAccountProviderUnavailable("retired"));
    }

    [Fact]
    public async Task AChangeDuringTheInitialBulkReadInvalidatesTheBoundEntry()
    {
        // Arrange
        var owner = Guid.NewGuid();
        using var host = HostWithChangeDuringInitialBulkRead(owner);

        // Act
        await using var user = await host.Services.OpenUserAsync(owner);

        // Assert
        Assert.True(user.Account("a")!.ChangeToken.HasChanged);
    }

    [Fact]
    public async Task TheFirstReadAfterAnInvalidatedBulkLoadRefreshesTheAccount()
    {
        // Arrange
        var owner = Guid.NewGuid();
        using var host = HostWithChangeDuringInitialBulkRead(owner);
        await using var user = await host.Services.OpenUserAsync(owner);

        // Act
        var account = await user.ReadAccountAsync("a", default);

        // Assert
        Assert.Equal("New name", account?.DisplayName);
    }

    [Fact]
    public async Task EachOpenedUserGetsItsOwnAccountStoresBeforeOwnerLinksRun()
    {
        // Arrange
        using var host = HostWithGoogleStore();
        var users = host.Services.GetRequiredService<TayOsUsers>();
        await using var alice = await users.OpenAsync(TestUsers.Identity(Guid.NewGuid()));

        // Act
        await using var bob = await users.OpenAsync(TestUsers.Identity(Guid.NewGuid()));

        // Assert
        var store = alice.AccountStore(ConnectedAccountProviders.Google);
        Assert.Same(store, alice.Features.Get<StoreReader.Seen>()?.Store);
        Assert.Same(store, alice.AccountStore(ConnectedAccountProviders.Google));
        Assert.NotSame(store, bob.AccountStore(ConnectedAccountProviders.Google));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestingAnUnregisteredAccountStoreThrows(bool credentialStore)
    {
        // Arrange
        using var host = HostWithGoogleStore();
        var users = host.Services.GetRequiredService<TayOsUsers>();
        await using var user = await users.OpenAsync(TestUsers.Identity(Guid.NewGuid()));
        Action requestStore = credentialStore
            ? () => user.CredentialAccountStore(ConnectedAccountProviders.Google)
            : () => user.AccountStore("unregistered");

        // Act & Assert
        Assert.Throws<InvalidOperationException>(requestStore);
    }

    [Fact]
    public async Task AnUnreadableGrantStaysKeyedWithoutProviderFeatures()
    {
        // Arrange
        var builder = NewAccountBuilder();
        var grant = AccountGrant.Unreadable("saved", "home", Guid.NewGuid(), MailAccountAccess.Read, "Saved account");
        AddAccountStore(builder, "home", grant);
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
    }

    [Theory]
    [InlineData(true, AccountGrantBindingStatus.ReconnectRequired)]
    [InlineData(false, AccountGrantBindingStatus.RevisionChanged)]
    public async Task BindingAnUnreadableGrantRequiresReconnectOnlyForItsCurrentRevision(
        bool current, AccountGrantBindingStatus expected)
    {
        // Arrange
        var builder = NewAccountBuilder();
        var grant = AccountGrant.Unreadable("saved", "home", Guid.NewGuid(), MailAccountAccess.Read, "Saved account");
        var store = AddAccountStore(builder, "home", grant);
        store.GetGrantAsync(grant.ConnectionId, Arg.Any<CancellationToken>()).Returns(grant);
        builder.Services.AddSingleton(Substitute.For<IAccountBindingClients>());
        builder.Services.AddSingleton<ConnectedAccountScopes>();
        using var host = builder.Build();
        await using var user = await host.Services.OpenUserAsync(Guid.NewGuid());
        var revision = current ? grant.Revision : Guid.NewGuid();

        // Act
        var result = await user.BindAccountAsync(grant.ConnectionId, revision, default);

        // Assert
        Assert.Equal((null, expected), result);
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

    private static IHost HostWithChangeDuringInitialBulkRead(Guid owner)
    {
        var builder = NewAccountBuilder();
        var grant = Grant("a", "home");
        var store = AddAccountStore(builder, "home", grant);
        AddAccountBinder(builder);
        var host = builder.Build();
        var publisher = host.Services.GetRequiredService<IOwnerChangePublisher>();
        store.LoadAllAsync(Arg.Any<CancellationToken>()).Returns(
            _ => { publisher.Publish(owner, ChangeTopic.Account("a")); return new[] { grant }; },
            _ => new[] { grant with { DisplayName = "New name" } });
        return host;
    }

    private static IHost HostWithGoogleStore()
    {
        var builder = NewBuilder();
        builder.Services.AddLogging()
            .AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(
                new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider())
            .AddSingleton(Substitute.For<IJobLifecycleStore>());
        builder.TayOs.AddGoogle().AddUserFeatures().AddFeatureProvider<IUserFeatureContext, StoreReader>();
        return builder.Build();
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
