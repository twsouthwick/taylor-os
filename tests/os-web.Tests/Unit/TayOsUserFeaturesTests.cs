using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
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

        await using var scope = await host.Services.CreateUserScopeAsync(owner);
        var user = scope.ServiceProvider.GetRequiredService<ITayOsUser>();

        Assert.Same(user, scope.ServiceProvider.GetRequiredService<ITayOsUser>());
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
    public async Task ResolvingTheUserBeforeTheChainRunsThrows()
    {
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUserScope>().Bind(TestUsers.Identity(Guid.NewGuid()));

        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<ITayOsUser>());
        Assert.Contains("hasn't been built", error.Message);
        Assert.Empty(scope.ServiceProvider.GetRequiredService<LinkLog>().Ran);
    }

    [Fact]
    public async Task UserIsBuiltOncePerScope()
    {
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var scope = await host.Services.CreateUserScopeAsync(Guid.NewGuid());
        var user = scope.ServiceProvider.GetRequiredService<ITayOsUser>();

        await scope.ServiceProvider.GetRequiredService<TayOsUserHost>().BuildAsync(default);

        Assert.Same(user, scope.ServiceProvider.GetRequiredService<TayOsUserHost>().User);
        Assert.Equal([nameof(Provider)], scope.ServiceProvider.GetRequiredService<LinkLog>().Ran);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("feed")]
    public async Task ChangesInvalidateOnlyTheAffectedOwnersUser(string kind)
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var a = await host.Services.CreateUserScopeAsync(alice);
        await using var b = await host.Services.CreateUserScopeAsync(bob);
        var aliceUser = a.ServiceProvider.GetRequiredService<ITayOsUser>();
        var bobUser = b.ServiceProvider.GetRequiredService<ITayOsUser>();

        Assert.NotSame(aliceUser, bobUser);
        Assert.Equal(alice, aliceUser.Features.Get<TestFeature>()!.Owner);
        Assert.Equal(bob, bobUser.Features.Get<TestFeature>()!.Owner);
        var changes = host.Services.GetRequiredService<IOwnerChangePublisher>();
        changes.Publish(alice, kind == "account" ? ChangeTopic.Account("alias") : ChangeTopic.FeedSources);

        Assert.True(aliceUser.ChangeToken.HasChanged);
        Assert.False(bobUser.ChangeToken.HasChanged);
    }

    [Fact]
    public async Task RefreshRebuildsTheSameUserOnlyAfterItsChangeTokenFires()
    {
        var owner = Guid.NewGuid();
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>();
        using var host = builder.Build();
        await using var scope = await host.Services.CreateUserScopeAsync(owner);
        var user = scope.ServiceProvider.GetRequiredService<ITayOsUser>();
        var refresh = scope.ServiceProvider.GetRequiredService<ITayOsUserRefresh>();
        var log = scope.ServiceProvider.GetRequiredService<LinkLog>();

        await refresh.RefreshAsync(default);
        Assert.Equal([nameof(Provider)], log.Ran);

        user.Features.Set(new TestFeature(owner, "stale"));
        host.Services.GetRequiredService<IOwnerChangePublisher>().Publish(owner, ChangeTopic.FeedSources);
        await refresh.RefreshAsync(default);

        Assert.Same(user, scope.ServiceProvider.GetRequiredService<ITayOsUser>());
        Assert.Equal([nameof(Provider), nameof(Provider)], log.Ran);
        Assert.Equal(new TestFeature(owner, "provider"), user.Features.Get<TestFeature>());
        Assert.False(user.ChangeToken.HasChanged);
        host.Services.GetRequiredService<IOwnerChangePublisher>().Publish(owner, ChangeTopic.FeedSources);
        Assert.True(user.ChangeToken.HasChanged);
    }

    [Fact]
    public async Task RefreshRemovesFeaturesTheRebuiltChainNoLongerAdds()
    {
        var owner = Guid.NewGuid();
        var builder = NewBuilder();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, Provider>()
            .AddFeatureProvider<IUserFeatureContext, RemoveAfterFirstBuild>(order: 10);
        using var host = builder.Build();
        await using var scope = await host.Services.CreateUserScopeAsync(owner);
        var user = scope.ServiceProvider.GetRequiredService<ITayOsUser>();
        Assert.NotNull(user.Features.Get<RemovedFeature>());

        host.Services.GetRequiredService<IOwnerChangePublisher>().Publish(owner, ChangeTopic.Account("work"));
        await scope.ServiceProvider.GetRequiredService<ITayOsUserRefresh>().RefreshAsync(default);

        Assert.Null(user.Features.Get<RemovedFeature>());
        Assert.NotNull(user.Features.Get<TestFeature>());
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

    private sealed class Provider(LinkLog log) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, CancellationToken ct)
        {
            log.Ran.Add(nameof(Provider));
            context.Host.Features.Set(new TestFeature(context.Host.Id, "provider"));
            context.Host.Features.Set(new RemovedFeature());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Override(LinkLog log) : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, CancellationToken ct)
        {
            await Task.Yield();
            log.Ran.Add(nameof(Override));
            var earlier = context.Host.Features.Get<TestFeature>()!;
            context.Host.Features.Set(earlier with { Source = $"override of {earlier.Source}" });
        }
    }

    private sealed class RemoveAfterFirstBuild(LinkLog log) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, CancellationToken ct)
        {
            if (log.Ran.Count(link => link == nameof(Provider)) > 1)
            {
                context.Host.Features.Set<RemovedFeature>(null);
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Remover(LinkLog log) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, CancellationToken ct)
        {
            log.Ran.Add(nameof(Remover));
            context.Host.Features.Set<RemovedFeature>(null);
            return ValueTask.CompletedTask;
        }
    }
}
