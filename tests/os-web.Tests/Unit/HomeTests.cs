using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Pages;
using TayOs.Components.Panes;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class HomeTests
{
    [Fact]
    public async Task DashboardRefreshesAtTheFakeDeadlineWithoutAnOwnerSignal()
    {
        await using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var time = new FakeTimeProvider();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(owner, Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        RegisterServices(ui, orchestrator, time);
        var home = ui.Render<Home>();
        await orchestrator.Received(2).GetAllAsync(owner, Arg.Any<CancellationToken>());
        var item = new WorkItemProgress("sample", "mail", "Review", WorkItemStatus.Completed, 100, "Done.",
            time.GetUtcNow(), [], []);
        orchestrator.GetAllAsync(owner, Arg.Any<CancellationToken>()).Returns(new[] { item });

        time.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.Empty(home.FindComponent<DashboardShell>().Instance.WorkItems);
        time.Advance(TimeSpan.FromMilliseconds(1));

        home.WaitForAssertion(() => Assert.Same(item, Assert.Single(home.FindComponent<DashboardShell>().Instance.WorkItems)));
        await orchestrator.Received(3).GetAllAsync(owner, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DashboardClearsThePreviousOwnersJobsAndIgnoresObsoleteAuthentication()
    {
        await using var ui = new BunitContext();
        var first = Guid.NewGuid();
        var obsolete = Guid.NewGuid();
        var current = Guid.NewGuid();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(first, Arg.Any<CancellationToken>()).Returns(new[] { Job("first") });
        orchestrator.GetAllAsync(current, Arg.Any<CancellationToken>()).Returns(new[] { Job("current") });
        RegisterServices(ui, orchestrator, new FakeTimeProvider());

        var dashboard = ui.Render<CascadingValue<Task<AuthenticationState>>>(parameters => SetAuthentication(parameters, Task.FromResult(Authenticate(first))));
        var shell = dashboard.FindComponent<DashboardShell>();
        Assert.Equal("first", Assert.Single(shell.Instance.WorkItems).Id);

        var pending = new TaskCompletionSource<AuthenticationState>();
        dashboard.Render(parameters => SetAuthentication(parameters, pending.Task));
        Assert.Empty(shell.Instance.WorkItems);

        dashboard.Render(parameters => SetAuthentication(parameters, Task.FromResult(Authenticate(current))));
        Assert.Equal("current", Assert.Single(shell.Instance.WorkItems).Id);

        await dashboard.InvokeAsync(() => pending.SetResult(Authenticate(obsolete)));
        await orchestrator.DidNotReceive().GetAllAsync(obsolete, Arg.Any<CancellationToken>());
        Assert.Equal("current", Assert.Single(shell.Instance.WorkItems).Id);
    }

    private static void RegisterServices(BunitContext ui, IAgentOrchestratorService orchestrator, FakeTimeProvider time)
    {
        ui.Services.AddSingleton(orchestrator);
        ui.Services.AddSingleton<TimeProvider>(time);
        ui.Services.AddSingleton<JobSignals>();
        ui.Services.AddSingleton(Substitute.For<ISharedCache>());
        ui.Services.AddSingleton(Substitute.For<IJobQueue>());
        ui.Services.AddSingleton<JobLogStore>();
        ui.Services.AddSingleton(new PaneViewManager([]));
    }

    private static AuthenticationState Authenticate(Guid owner) =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], "test")));

    private static void SetAuthentication(ComponentParameterCollectionBuilder<CascadingValue<Task<AuthenticationState>>> parameters,
        Task<AuthenticationState> authentication) =>
        parameters.Add(cascade => cascade.Value, authentication).AddChildContent<Home>();

    private static WorkItemProgress Job(string id) =>
        new(id, "test", "Synthetic job", WorkItemStatus.Completed, 100, "Done.", DateTimeOffset.UnixEpoch, [], []);
}
