using Microsoft.AspNetCore.Http.Features;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Models;
using TayOs.Services;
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
    public void ScopeBuildsAReadOnlyUserAndOnlyResolvesRequestedFeatures()
    {
        var owner = Guid.NewGuid();
        var builder = NewBuilder();
        builder.Services.AddScoped<ICurrentUser>(_ => new FixedUser(owner));
        builder.Services.AddOwnerChanges();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        TayOsUserFeatures.Register(builder.TayOs);
        builder.TayOs.AddUserFeatureContributor<TestContributor>();
        using var host = builder.Build();
        using var scope = host.Services.CreateScope();

        // The platform account and feed dependencies aren't registered here. Reading another feature must not touch them.
        var user = scope.ServiceProvider.GetRequiredService<ITayOsUser>();
        var contributor = scope.ServiceProvider.GetServices<IUserFeatureContributor>().OfType<TestContributor>().Single();
        Assert.Same(user, scope.ServiceProvider.GetRequiredService<ITayOsUser>());
        Assert.Equal(owner, user.Id);
        Assert.True(user.Features.IsReadOnly);
        Assert.Throws<InvalidOperationException>(() => user.Features.Set(new TestFeature(Guid.Empty)));
        Assert.Equal(0, contributor.Created);

        var feature = user.Features.GetRequiredFeature<TestFeature>();
        Assert.Equal(owner, feature.Owner);
        Assert.Same(feature, user.Features.GetRequiredFeature<TestFeature>());
        Assert.Equal(1, contributor.Created);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("feed")]
    public void ChangesInvalidateOnlyTheAffectedOwnersUser(string kind)
    {
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var owners = new Queue<Guid>([alice, bob]);
        var builder = NewBuilder();
        builder.Services.AddScoped<ICurrentUser>(_ => new FixedUser(owners.Dequeue()));
        builder.Services.AddOwnerChanges();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        TayOsUserFeatures.Register(builder.TayOs);
        builder.TayOs.AddUserFeatureContributor<TestContributor>();
        using var host = builder.Build();
        using var a = host.Services.CreateScope();
        using var b = host.Services.CreateScope();
        var aliceUser = a.ServiceProvider.GetRequiredService<ITayOsUser>();
        var bobUser = b.ServiceProvider.GetRequiredService<ITayOsUser>();

        Assert.NotSame(aliceUser, bobUser);
        Assert.Equal(alice, aliceUser.Features.GetRequiredFeature<TestFeature>().Owner);
        Assert.Equal(bob, bobUser.Features.GetRequiredFeature<TestFeature>().Owner);
        var changes = host.Services.GetRequiredService<IOwnerChangePublisher>();
        changes.Publish(alice, kind == "account" ? ChangeTopic.Account("alias") : ChangeTopic.FeedSources);

        Assert.True(aliceUser.ChangeToken.HasChanged);
        Assert.False(bobUser.ChangeToken.HasChanged);
    }

    private static HostApplicationBuilder NewBuilder() =>
        Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });

    private sealed record TestFeature(Guid Owner);

    private sealed class TestContributor : IUserFeatureContributor
    {
        public int Created { get; private set; }

        public void Contribute(ITayOsUserBuilder user)
        {
            var id = user.Id;
            user.AddFeature(() =>
            {
                Created++;
                return new TestFeature(id);
            });
        }
    }

    private sealed class FixedUser(Guid id) : ICurrentUser
    {
        public TayOsUser User { get; } = TayOsUser.FromAuthenticatedPrincipal(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(TayOsUser.OwnerClaimType, id.ToString())], "test")))!;
    }
}
