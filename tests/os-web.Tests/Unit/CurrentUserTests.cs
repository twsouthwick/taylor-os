using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class CurrentUserTests
{
    [Fact]
    public async Task HttpBindsTheAuthenticatedOwnerToOnlyThatRequest()
    {
        using var services = UserFeatureServices();
        using var first = services.CreateScope();
        using var second = services.CreateScope();
        var owner = Guid.NewGuid();
        var context = new DefaultHttpContext { RequestServices = first.ServiceProvider, User = Principal(owner) };

        await HttpCurrentUser.BindAsync(context, request =>
        {
            Assert.Equal(owner, request.GetTayOsUser().Id);
            Assert.Equal(owner, request.RequestServices.GetRequiredService<ICurrentUser>().User.Id);
            Assert.Equal(owner, request.RequestServices.GetRequiredService<ITayOsUser>().Id);
            return Task.CompletedTask;
        });
        Assert.Equal(1, first.ServiceProvider.GetRequiredService<BuildCount>().Value);

        context = new DefaultHttpContext { RequestServices = second.ServiceProvider };
        await HttpCurrentUser.BindAsync(context, request =>
        {
            Assert.Throws<UnauthorizedAccessException>(() => request.GetTayOsUser());
            Assert.Throws<UnauthorizedAccessException>(() => request.RequestServices.GetRequiredService<ICurrentUser>().User);
            Assert.Throws<InvalidOperationException>(() => request.RequestServices.GetRequiredService<ITayOsUser>());
            return Task.CompletedTask;
        });
        Assert.Equal(0, second.ServiceProvider.GetRequiredService<BuildCount>().Value);
    }

    [Fact]
    public async Task CircuitFailsClosedDuringRevalidationAndNeverSwitchesOwner()
    {
        var owner = Guid.NewGuid();
        using var services = UserFeatureServices();
        using var circuitScope = services.CreateScope();
        var scope = circuitScope.ServiceProvider.GetRequiredService<CurrentUserScope>();
        var authentication = new TestAuthentication(Principal(owner));
        using var circuit = new CircuitCurrentUser(authentication, scope, circuitScope.ServiceProvider);
        await circuit.OnCircuitOpenedAsync(null!, default);
        var user = scope.User;
        Assert.Equal(owner, user.Id);
        var built = circuitScope.ServiceProvider.GetRequiredService<ITayOsUser>();
        Assert.Equal(owner, built.Id);

        var verified = new TaskCompletionSource<AuthenticationState>();
        authentication.Set(verified.Task);
        Assert.Throws<UnauthorizedAccessException>(() => scope.User);
        verified.SetResult(new(Principal(owner)));
        var calls = 0;
        var dispatch = circuit.CreateInboundActivityHandler(_ => { calls++; return Task.CompletedTask; });
        await dispatch(null!);
        await circuit.OnConnectionUpAsync(null!, default);
        Assert.Same(user, scope.User);
        Assert.Same(built, circuitScope.ServiceProvider.GetRequiredService<ITayOsUser>());
        Assert.Equal(1, circuitScope.ServiceProvider.GetRequiredService<BuildCount>().Value);

        // A feed-source change rebinds the same user's entries before the next inbound activity.
        services.GetRequiredService<IOwnerChangePublisher>().Publish(owner, ChangeTopic.FeedSources);
        await dispatch(null!);
        Assert.Same(built, circuitScope.ServiceProvider.GetRequiredService<ITayOsUser>());
        Assert.False(built.ChangeToken.HasChanged);
        Assert.Equal(2, circuitScope.ServiceProvider.GetRequiredService<BuildCount>().Value);

        authentication.Set(Task.FromResult(new AuthenticationState(Principal(Guid.NewGuid()))));
        authentication.Set(Task.FromResult(new AuthenticationState(Principal(owner))));
        Assert.Throws<UnauthorizedAccessException>(() => scope.User);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => dispatch(null!));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => circuit.OnConnectionUpAsync(null!, default));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task PaneReadsTheCascadedUser()
    {
        await using var ui = new BunitContext();
        ui.Services.AddTaylorOsExecutionScopes();
        ui.Services.AddCascadingValue(sp => sp.GetRequiredService<ICurrentUser>());
        var user = TestUsers.Identity(Guid.NewGuid());
        ui.Services.GetRequiredService<CurrentUserScope>().Bind(user);

        var pane = ui.Render<UserPane>(p => p.Add(c => c.Context, new PaneViewContext([], null, default, default)));

        Assert.Equal(user.Id.ToString(), pane.Markup);
    }

    [Fact]
    public void UserHasNoApplicationAccessibleConstructorOrPublicRawIdFactory()
    {
        Assert.All(typeof(TayOsUser).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
            constructor => Assert.True(constructor.IsPrivate));
        Assert.DoesNotContain(typeof(TayOsUser).GetMethods(BindingFlags.Public | BindingFlags.Static),
            method => method.ReturnType == typeof(TayOsUser) && method.GetParameters().Any(p => p.ParameterType == typeof(Guid)));
        Assert.Equal(["TayOs.Data"], typeof(TayOsUser).Assembly
            .GetCustomAttributes<InternalsVisibleToAttribute>().Select(friend => friend.AssemblyName)
            .Order(StringComparer.OrdinalIgnoreCase));
    }

    private static ServiceProvider UserFeatureServices()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(
            new Microsoft.Extensions.Hosting.HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddTaylorOsExecutionScopes();
        builder.Services.AddOwnerChanges();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<BuildCount>();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, CountBuilds>();
        return builder.Services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class BuildCount
    {
        public int Value { get; set; }
    }

    private sealed class CountBuilds(BuildCount count) : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, CancellationToken ct)
        {
            count.Value++;
            return ValueTask.CompletedTask;
        }
    }

    private static ClaimsPrincipal Principal(Guid owner) =>
        new(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], "test"));

    private sealed class TestAuthentication(ClaimsPrincipal initial) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(initial));

        internal void Set(Task<AuthenticationState> state) => NotifyAuthenticationStateChanged(state);
    }

    private sealed class UserPane : PaneComponent
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, User.Id);
    }
}
