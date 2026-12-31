using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class TayOsUserBoundaryTests
{
    private static readonly Guid Owner = Guid.NewGuid();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWaitingCircuitShowsLoadingOnlyWithoutPrerenderedContent(bool prerendered)
    {
        // Arrange
        var users = new PendingUsers();
        await using var ui = CreateContext(users, prerendered);

        // Act
        var boundary = Render(ui);

        // Assert
        if (prerendered)
            Assert.Empty(boundary.FindAll(".user-loading"));
        else
            Assert.Equal("Opening your dashboard…", boundary.Find("p.user-loading[role=status]").TextContent);
        Assert.Empty(boundary.FindAll("output"));
        Assert.Equal(Owner, Assert.Single(users.Opened).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACompletedCircuitOpenCascadesTheUser(bool prerendered)
    {
        // Arrange
        var users = new PendingUsers();
        await using var ui = CreateContext(users, prerendered);
        var boundary = Render(ui);

        // Act
        var user = users.Complete();

        // Assert
        boundary.WaitForAssertion(() => Assert.Equal(Owner.ToString(), boundary.Find("output").TextContent));
        Assert.Empty(boundary.FindAll(".user-loading"));
        Assert.Same(user, boundary.FindComponent<UserReader>().Instance.User);
        Assert.False(user.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposingTheCircuitDisposesItsUser(bool prerendered)
    {
        // Arrange
        var users = new PendingUsers();
        await using var ui = CreateContext(users, prerendered);
        var boundary = Render(ui);
        var user = users.Complete();
        boundary.WaitForElement("output");

        // Act
        await ui.DisposeComponentsAsync();

        // Assert
        Assert.True(user.Disposed);
    }

    [Fact]
    public async Task AParameterDeliveryDuringAPendingOpenSharesItInsteadOfOpeningAnotherUser()
    {
        // Arrange
        var users = new PendingUsers();
        await using var ui = CreateContext(users, prerendered: true);
        var boundary = Render(ui);

        // Act
        // The first delivery still awaits the open when the next one reaches the component's lifecycle.
        boundary.Render(parameters => parameters.Add(p => p.ChildContent, ReadUser));
        var user = users.Complete();

        // Assert
        boundary.WaitForAssertion(() => Assert.Equal(Owner.ToString(), boundary.Find("output").TextContent));
        Assert.Single(users.Opened);
        Assert.Same(user, boundary.FindComponent<UserReader>().Instance.User);
    }

    [Fact]
    public async Task APrerenderUsesTheRequestsUserWithoutOpeningOne()
    {
        // Arrange
        var users = new PendingUsers();
        await using var ui = CreateContext(users);
        var requestUser = new OpenedUser(Owner);
        var http = new DefaultHttpContext();
        http.Features.Set<ITayOsUser>(requestUser);

        // Act
        var boundary = RenderRequest(ui, http);

        // Assert
        Assert.Empty(boundary.FindAll(".user-loading"));
        Assert.Equal(Owner.ToString(), boundary.Find("output").TextContent);
        Assert.Empty(users.Opened);
    }

    [Fact]
    public async Task DisposingAPrerenderLeavesTheRequestsUserOpen()
    {
        // Arrange
        var users = new PendingUsers();
        await using var ui = CreateContext(users);
        var requestUser = new OpenedUser(Owner);
        var http = new DefaultHttpContext();
        http.Features.Set<ITayOsUser>(requestUser);
        RenderRequest(ui, http);

        // Act
        await ui.DisposeComponentsAsync();

        // Assert
        Assert.False(requestUser.Disposed);
    }

    private static IRenderedComponent<TayOsUserBoundary> RenderRequest(BunitContext ui, HttpContext http) =>
        ui.Render<TayOsUserBoundary>(parameters => parameters
            .AddCascadingValue(http)
            .AddCascadingValue(Authentication(Owner))
            .Add(p => p.ChildContent, ReadUser));

    [Fact]
    public async Task WithoutAnOwnerTheContentRendersWithNoUser()
    {
        // Arrange
        var users = new PendingUsers();
        await using var ui = CreateContext(users);

        // Act
        var boundary = ui.Render<TayOsUserBoundary>(parameters => parameters
            .AddCascadingValue(Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity()))))
            .Add(p => p.ChildContent, ReadUser));

        // Assert
        boundary.WaitForAssertion(() => Assert.Equal("none", boundary.Find("output").TextContent));
        Assert.Empty(users.Opened);
    }

    private static BunitContext CreateContext(PendingUsers users, bool prerendered = false)
    {
        var ui = new BunitContext();
        ui.Services.AddSingleton<TayOsUsers>(users);
        var state = ui.AddBunitPersistentComponentState();
        if (prerendered)
            state.Persist(TayOsUserBoundary.PrerenderedKey, true);
        return ui;
    }

    private static IRenderedComponent<TayOsUserBoundary> Render(BunitContext ui) =>
        ui.Render<TayOsUserBoundary>(parameters => parameters
            .AddCascadingValue(Authentication(Owner))
            .Add(p => p.ChildContent, ReadUser));

    private static readonly RenderFragment ReadUser = builder =>
    {
        builder.OpenComponent<UserReader>(0);
        builder.CloseComponent();
    };

    private static Task<AuthenticationState> Authentication(Guid owner) => Task.FromResult(new AuthenticationState(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], "test"))));

    private sealed class UserReader : ComponentBase
    {
        [CascadingParameter]
        public ITayOsUser? User { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "output");
            builder.AddContent(1, User?.Id.ToString() ?? "none");
            builder.CloseElement();
        }
    }

    private sealed class PendingUsers : TayOsUsers
    {
        private readonly TaskCompletionSource<IOpenTayOsUser> _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private OpenedUser? _user;

        public List<TayOsUser> Opened { get; } = [];

        public override async ValueTask<IOpenTayOsUser> OpenAsync(TayOsUser owner, CancellationToken ct = default)
        {
            Opened.Add(owner);
            _user = new OpenedUser(owner.Id);
            return await _open.Task.WaitAsync(ct);
        }

        public OpenedUser Complete()
        {
            var user = _user ?? throw new InvalidOperationException("No user is being opened.");
            _open.SetResult(user);
            return user;
        }
    }

    private sealed class OpenedUser(Guid id) : IOpenTayOsUser
    {
        private readonly ITayOsUser _user = TestUsers.Features(id);

        public bool Disposed { get; private set; }
        public Guid Id => id;
        public Microsoft.AspNetCore.Http.Features.IFeatureCollection Features => _user.Features;
        public Microsoft.Extensions.Primitives.IChangeToken ChangeToken => _user.ChangeToken;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
