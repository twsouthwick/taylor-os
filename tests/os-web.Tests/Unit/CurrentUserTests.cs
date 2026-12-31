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
        // Arrange
        using var services = UserFeatureServices();
        using var first = services.CreateScope();
        var builds = services.GetRequiredService<Builds>();
        var owner = Guid.NewGuid();
        var context = new DefaultHttpContext { RequestServices = first.ServiceProvider, User = Principal(owner) };
        ITayOsUser? opened = null;
        ITayOsUser? feature = null;
        ITayOsUser? service = null;
        var disposedDuringRequest = -1;

        // Act
        await HttpCurrentUser.BindAsync(context, request =>
        {
            opened = request.GetTayOsUser();
            feature = request.Features.Get<ITayOsUser>();
            service = request.RequestServices.GetService<ITayOsUser>();
            disposedDuringRequest = builds.Disposed;
            return Task.CompletedTask;
        });

        // Assert
        Assert.NotNull(opened);
        Assert.Equal(owner, opened.Id);
        Assert.Same(opened, feature);
        Assert.Null(service);
        Assert.Equal(0, disposedDuringRequest);
        Assert.Equal(1, builds.Value);
        Assert.Equal(1, builds.Disposed);
        Assert.Null(context.Features.Get<ITayOsUser>());
    }

    [Fact]
    public async Task AnAnonymousRequestCannotOpenAUser()
    {
        // Arrange
        using var services = UserFeatureServices();
        using var scope = services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        Exception? error = null;
        ITayOsUser? service = null;

        // Act
        await HttpCurrentUser.BindAsync(context, request =>
        {
            error = Record.Exception(() => request.GetTayOsUser());
            service = request.RequestServices.GetService<ITayOsUser>();
            return Task.CompletedTask;
        });

        // Assert
        Assert.IsType<UnauthorizedAccessException>(error);
        Assert.Null(service);
        Assert.Equal(0, services.GetRequiredService<Builds>().Value);
    }

    [Fact]
    public async Task HttpDisposesTheUserWhenTheRequestFails()
    {
        // Arrange
        using var services = UserFeatureServices();
        using var scope = services.CreateScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = Principal(Guid.NewGuid()) };

        // Act
        var error = await Record.ExceptionAsync(() =>
            HttpCurrentUser.BindAsync(context, _ => throw new InvalidOperationException("Failed.")));

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(1, services.GetRequiredService<Builds>().Disposed);
        Assert.Null(context.Features.Get<ITayOsUser>());
    }

    [Fact]
    public async Task OpeningACircuitDoesNotBuildAUser()
    {
        // Arrange
        var owner = Guid.NewGuid();
        using var services = UserFeatureServices();
        var authentication = new TestAuthentication(Principal(owner));
        using var circuit = new CircuitCurrentUser(authentication);

        // Act
        await circuit.OnCircuitOpenedAsync(null!, default);

        // Assert
        Assert.Equal(0, services.GetRequiredService<Builds>().Value);
    }

    [Fact]
    public async Task InboundActivityWaitsUntilTheOriginalOwnerIsVerified()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var authentication = new TestAuthentication(Principal(owner));
        using var circuit = new CircuitCurrentUser(authentication);
        await circuit.OnCircuitOpenedAsync(null!, default);
        var verified = new TaskCompletionSource<AuthenticationState>();
        authentication.Set(verified.Task);
        var calls = 0;
        var dispatch = circuit.CreateInboundActivityHandler(_ => { calls++; return Task.CompletedTask; });

        // Act
        var pending = dispatch(null!);
        var completedBeforeVerification = pending.IsCompleted;
        var callsBeforeVerification = calls;
        verified.SetResult(new(Principal(owner)));
        await pending;

        // Assert
        Assert.False(completedBeforeVerification);
        Assert.Equal(0, callsBeforeVerification);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ACircuitReconnectsWhenTheOriginalOwnerIsVerified()
    {
        // Arrange
        var owner = Guid.NewGuid();
        var authentication = new TestAuthentication(Principal(owner));
        using var circuit = new CircuitCurrentUser(authentication);
        await circuit.OnCircuitOpenedAsync(null!, default);
        authentication.Set(Task.FromResult(new AuthenticationState(Principal(owner))));

        // Act
        var error = await Record.ExceptionAsync(() => circuit.OnConnectionUpAsync(null!, default));

        // Assert
        Assert.Null(error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACircuitRejectsActivityAndReconnectAfterAnOwnerChange(bool reconnect)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var authentication = new TestAuthentication(Principal(owner));
        using var circuit = new CircuitCurrentUser(authentication);
        await circuit.OnCircuitOpenedAsync(null!, default);
        var calls = 0;
        var dispatch = circuit.CreateInboundActivityHandler(_ => { calls++; return Task.CompletedTask; });
        authentication.Set(Task.FromResult(new AuthenticationState(Principal(Guid.NewGuid()))));
        authentication.Set(Task.FromResult(new AuthenticationState(Principal(owner))));

        // Act
        var error = await Record.ExceptionAsync(() =>
            reconnect ? circuit.OnConnectionUpAsync(null!, default) : dispatch(null!));

        // Assert
        Assert.IsType<UnauthorizedAccessException>(error);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task PaneReadsTheCascadedUser()
    {
        // Arrange
        await using var ui = new BunitContext();
        var user = TestUsers.Features(Guid.NewGuid());
        ui.Services.AddCascadingValue(_ => user);

        // Act
        var pane = ui.Render<UserPane>(p => p.Add(c => c.Context, new PaneViewContext([], null, default, default)));

        // Assert
        Assert.Equal(user.Id.ToString(), pane.Markup);
    }

    [Fact]
    public void UserHasNoApplicationAccessibleConstructorOrPublicRawIdFactory()
    {
        // Arrange
        var userType = typeof(TayOsUser);

        // Act
        var surface = (
            Constructors: userType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
            PublicStaticMethods: userType.GetMethods(BindingFlags.Public | BindingFlags.Static),
            Friends: userType.Assembly.GetCustomAttributes<InternalsVisibleToAttribute>());

        // Assert
        Assert.All(surface.Constructors, constructor => Assert.True(constructor.IsPrivate));
        Assert.DoesNotContain(surface.PublicStaticMethods,
            method => method.ReturnType == typeof(TayOsUser) && method.GetParameters().Any(p => p.ParameterType == typeof(Guid)));
        Assert.Equal(["TayOs.Data"], surface.Friends.Select(friend => friend.AssemblyName)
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
