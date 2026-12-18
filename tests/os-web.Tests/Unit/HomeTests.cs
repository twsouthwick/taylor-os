using System.Security.Claims;
using Bunit;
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
        ui.Services.AddSingleton(orchestrator);
        ui.Services.AddSingleton<TimeProvider>(time);
        ui.Services.AddSingleton<JobSignals>();
        ui.Services.AddSingleton(Substitute.For<ISharedCache>());
        ui.Services.AddSingleton(Substitute.For<IJobQueue>());
        ui.Services.AddSingleton<JobLogStore>();
        ui.Services.AddSingleton(new PaneViewManager([]));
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
}
