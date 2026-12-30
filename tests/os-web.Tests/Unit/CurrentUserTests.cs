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
using TayOs.Testing.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class CurrentUserTests
{
    [Fact]
    public async Task AnAuthenticatedOwnerOpensOnlyTheirOwnUser()
    {
        // Arrange
        await using var host = new TayOsTestHost().Configure(_ => { });
        var owner = Guid.NewGuid();
        using var cancellation = new CancellationTokenSource();
        var observed = CancellationToken.None;

        // Act
        await using var user = await RequestOwner.OpenAsync(Principal(owner), async (identity, ct) =>
        {
            observed = ct;
            return await host.OpenUserAsync(identity.Id, ct: ct);
        }, cancellation.Token);

        // Assert
        Assert.Equal(owner, user?.Id);
        Assert.Equal(cancellation.Token, observed);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("duplicate")]
    public async Task APrincipalWithoutOneValidAuthenticatedOwnerDoesNotOpenAUser(string scenario)
    {
        // Arrange
        var owner = new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString());
        Claim[] claims = scenario switch
        {
            "missing" => [],
            "malformed" => [new(OwnerIdentity.ClaimType, "invalid")],
            "duplicate" => [owner, owner],
            _ => [owner]
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, scenario == "anonymous" ? null : "test"));

        // Act
        var user = await RequestOwner.OpenAsync(principal, (_, _) => throw new InvalidOperationException("Unexpected user open."),
            default);

        // Assert
        Assert.Null(user);
    }

    [Fact]
    public async Task HttpOpensTheOwnersUserForOnlyThatRequestAndDisposesItAfterwards()
    {
        using var services = UserFeatureServices();
        using var first = services.CreateScope();
        using var second = services.CreateScope();
        var builds = services.GetRequiredService<Builds>();
        var owner = Guid.NewGuid();
        var context = new DefaultHttpContext { RequestServices = first.ServiceProvider, User = Principal(owner) };

        ITayOsUser? opened = null;
        await HttpCurrentUser.BindAsync(context, request =>
        {
            opened = request.GetTayOsUser();
            Assert.Equal(owner, opened.Id);
            Assert.Same(opened, request.Features.Get<ITayOsUser>());
            Assert.Null(request.RequestServices.GetService<ITayOsUser>());
            Assert.Equal(0, builds.Disposed);
            return Task.CompletedTask;
        });
        Assert.NotNull(opened);
        Assert.Equal(1, builds.Value);
        Assert.Equal(1, builds.Disposed);
        Assert.Null(context.Features.Get<ITayOsUser>());

        context = new DefaultHttpContext { RequestServices = second.ServiceProvider };
        await HttpCurrentUser.BindAsync(context, request =>
        {
            Assert.Throws<UnauthorizedAccessException>(() => request.GetTayOsUser());
            Assert.Null(request.RequestServices.GetService<ITayOsUser>());
            return Task.CompletedTask;
        });
        Assert.Equal(1, builds.Value);
    }

    [Fact]
    public async Task HttpDisposesTheUserWhenTheRequestFails()
    {
        using var services = UserFeatureServices();
        using var scope = services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = Principal(Guid.NewGuid()) };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HttpCurrentUser.BindAsync(context, _ => throw new InvalidOperationException("Failed.")));

        Assert.Equal(1, services.GetRequiredService<Builds>().Disposed);
        Assert.Null(context.Features.Get<ITayOsUser>());
    }

    [Fact]
    public async Task CircuitOnlyVerifiesItsOwnerAndRejectsAnOwnerChange()
    {
        var owner = Guid.NewGuid();
        using var services = UserFeatureServices();
        var authentication = new TestAuthentication(Principal(owner));
        using var circuit = new CircuitCurrentUser(authentication);
        await circuit.OnCircuitOpenedAsync(null!, default);
        // Opening the circuit verifies the owner without building a user; the user boundary opens it.
        Assert.Equal(0, services.GetRequiredService<Builds>().Value);

        var verified = new TaskCompletionSource<AuthenticationState>();
        authentication.Set(verified.Task);
        var calls = 0;
        var dispatch = circuit.CreateInboundActivityHandler(_ => { calls++; return Task.CompletedTask; });
        var pending = dispatch(null!);
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, calls);
        verified.SetResult(new(Principal(owner)));
        await pending;
        await circuit.OnConnectionUpAsync(null!, default);
        Assert.Equal(1, calls);

        authentication.Set(Task.FromResult(new AuthenticationState(Principal(Guid.NewGuid()))));
        authentication.Set(Task.FromResult(new AuthenticationState(Principal(owner))));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => dispatch(null!));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => circuit.OnConnectionUpAsync(null!, default));
        Assert.Equal(1, calls);
        Assert.Equal(0, services.GetRequiredService<Builds>().Value);
    }

    [Fact]
    public async Task PaneReadsTheCascadedUser()
    {
        await using var ui = new BunitContext();
        var user = TestUsers.Features(Guid.NewGuid());
        ui.Services.AddCascadingValue(_ => user);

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
        builder.Services.AddSingleton<Builds>();
        builder.TayOs.AddUserFeatures().AddFeatureProvider<IUserFeatureContext, CountBuilds>();
        return builder.Services.BuildServiceProvider(validateScopes: true);
    }

    private sealed class Builds
    {
        public int Value;
        public int Disposed;
    }

    private sealed class CountBuilds : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var builds = context.Services.GetRequiredService<Builds>();
            Interlocked.Increment(ref builds.Value);
            context.RegisterForDispose(new Release(builds));
            return next();
        }

        private sealed class Release(Builds builds) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref builds.Disposed);
                return ValueTask.CompletedTask;
            }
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
        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, User!.Id);
    }
}
