using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Jobs;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Tests.Infrastructure;

/// <summary>Binds a synthetic owner's user scope, as a request, circuit or claimed job would.</summary>
internal static class TestUsers
{
    public static ICurrentUser User(Guid owner) => CurrentUserScope.ForTest(owner);

    public static TayOsUser Identity(Guid owner) =>
        TayOsUser.FromAuthenticatedPrincipal(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(TayOsUser.OwnerClaimType, owner.ToString())], "test")))
        ?? throw new ArgumentException("A Taylor OS owner ID is required.", nameof(owner));

    /// <summary>
    /// The worker's context for <paramref name="job"/>, running as <paramref name="user"/> or, by default, a user with
    /// the snapshot's owner ID and no connected accounts.
    /// </summary>
    public static WorkerJobContext Execution(JobSnapshot job, IJobLeaseStore leases, ILogger? logger = null,
        ITayOsUser? user = null, JobConnection connection = JobConnection.Required) =>
        new(job, user ?? Features(job.OwnerId), connection, leases, logger);

    /// <summary>The context the worker gives <paramref name="registration"/>'s handler in the user <paramref name="scope"/>.</summary>
    public static WorkerJobContext ExecutionIn(IServiceProvider scope, JobRegistration registration, JobSnapshot job,
        IJobLeaseStore leases, ILogger? logger = null) =>
        new(job, scope.GetRequiredService<ITayOsUser>(), registration.Connection, leases, logger);

    /// <summary>A user with <paramref name="owner"/>'s ID whose features are the given accounts and feed sources.</summary>
    public static ITayOsUser Features(Guid owner, IEnumerable<IConnectedAccount>? accounts = null, IEnumerable<IFeedSource>? feeds = null)
    {
        var user = Substitute.For<ITayOsUser>();
        var features = new FeatureCollection();
        foreach (var account in accounts ?? [])
            features.AddKeyed(account.Alias, account);
        foreach (var feed in feeds ?? [])
            features.AddFeed(feed);
        user.Id.Returns(owner);
        user.Features.Returns(features);
        user.ChangeToken.Returns(new CancellationChangeToken(CancellationToken.None));
        features.Set<IUserProviders>(new FakeProviderChoices([]));
        return user;
    }

    /// <summary>Explicitly opts the fixture's synthetic providers in instead of changing the production default.</summary>
    public static ITayOsBuilder AllowFakeProviders(this ITayOsBuilder builder) =>
        builder.AddFeatureProvider<IUserFeatureContext, FakeProviderChoicesLink>(order: int.MinValue);

    private sealed class FakeProviderChoicesLink(IEnumerable<IntegrationProvider> providers) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set<IUserProviders>(new FakeProviderChoices(providers));
            return next();
        }
    }

    private sealed class FakeProviderChoices(IEnumerable<IntegrationProvider> providers) : IUserProviders
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _choices = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IntegrationProviderChoice>>(
                [.. providers.Select(provider => new IntegrationProviderChoice(provider, _choices.GetValueOrDefault(provider.Id, true)))]);

        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) =>
            Task.FromResult(_choices.GetValueOrDefault(providerId, true));

        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct)
        {
            _choices[providerId] = enabled;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Registers the user features, so the worker can open each job's user, for hosts that run jobs without the rest of
    /// the platform.
    /// </summary>
    public static IServiceCollection AddJobTestUser(this IServiceCollection services)
    {
        services.AddTayOsUserHost();
        services.TryAddSingleton(TimeProvider.System);
        return services;
    }

    /// <summary>
    /// Cascades <paramref name="owner"/>'s user to the rendered components, as the dashboard's user boundary does. Its
    /// change feature watches <paramref name="changes"/>.
    /// </summary>
    public static ITayOsUser CascadeUser(this BunitContext context, Guid owner, IOwnerChanges changes)
    {
        var user = Features(owner);
        user.Features.Set<IUserChanges>(new UserChanges(changes));
        context.Services.AddCascadingValue(_ => user);
        return user;
    }

    internal sealed class UserChanges(IOwnerChanges changes) : IUserChanges
    {
        public IChangeToken Watch(ChangeTopic topic) => changes.Watch(topic);
    }

    public static void AddTestUserFeatures(this IServiceCollection services, Guid owner, IEnumerable<IConnectedAccount>? accounts = null) =>
        services.AddSingleton(Features(owner, accounts));

    /// <summary>Runs the registered user links on <paramref name="user"/>, as opening the user would, and returns it.</summary>
    public static async ValueTask<ITayOsUser> AddLinkedFeaturesAsync(this ITayOsUser user, IServiceProvider services,
        CancellationToken ct = default)
    {
        await services.GetRequiredService<IFeatureChain<IUserFeatureContext>>().AddFeaturesAsync(new LinkContext(user, services), ct);
        return user;
    }

    public static ValueTask BindAsync(this IFeatureProvider<IUserFeatureContext> link, ITayOsUser user, IServiceProvider services) =>
        link.AddFeaturesAsync(new LinkContext(user, services), () => ValueTask.CompletedTask, default);

    private sealed record LinkContext(ITayOsUser Host, IServiceProvider Services) : IUserFeatureContext
    {
        public void Watch(ChangeTopic topic) { }
    }

    /// <summary>Opens a user scope for <paramref name="owner"/> and builds its user, as a job would; the caller disposes it.</summary>
    public static ValueTask<AsyncServiceScope> CreateUserScopeAsync(this IServiceProvider services, Guid owner,
        CancellationToken ct = default) =>
        services.GetRequiredService<IServiceScopeFactory>().CreateUserScopeAsync(Identity(owner), ct);

    /// <summary>
    /// Binds <paramref name="owner"/> to the context's scope for services that still read the owner from DI, and cascades
    /// the owner's user as the dashboard's user boundary does. Call after the other registrations, since it resolves services.
    /// </summary>
    public static void BindCurrentUser(this BunitContext context, Guid owner)
    {
        context.Services.AddTaylorOsExecutionScopes();
        context.Services.AddCascadingValue(services =>
        {
            var user = Features(owner);
            user.Features.Set<IUserChanges>(new UserChanges(new LazyChanges(services)));
            return user;
        });
        context.Services.GetRequiredService<CurrentUserScope>().Bind(Identity(owner));
    }

    private sealed class LazyChanges(IServiceProvider services) : IOwnerChanges
    {
        // Without registered changes the pane's watches never fire.
        public IChangeToken Watch(ChangeTopic topic) => services.GetService<IOwnerChanges>()?.Watch(topic)
            ?? new CancellationChangeToken(CancellationToken.None);
    }

    /// <summary>Resolves <typeparamref name="T"/> from a new scope bound to <paramref name="owner"/>.</summary>
    public static T For<T>(this IServiceProvider services, Guid owner) where T : notnull
    {
        var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUserScope>().Bind(Identity(owner));
        return scope.ServiceProvider.GetRequiredService<T>();
    }
}

/// <summary>A current user a test can switch, for components that follow the signed-in owner.</summary>
internal sealed class SwitchableUser(Guid owner) : ICurrentUser
{
    public Guid Owner { get; set; } = owner;

    public TayOsUser User => TestUsers.Identity(Owner);
}
