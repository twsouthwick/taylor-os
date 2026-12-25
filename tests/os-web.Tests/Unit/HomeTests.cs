using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Layout;
using TayOs.Components.Pages;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Workstreams;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class HomeTests
{
    private const string OriginalJobId = "42c8b7e8-bbdf-4fab-b316-f91ab28efe23";
    private const string RetryJobId = "2334298a-53a1-4a74-90c1-6daf9efc97a4";

    [Fact]
    public async Task DashboardReevaluatesVisibilityFromRefreshedFeaturesAndKeepsUnreadablePanesVisible()
    {
        await using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var user = TestUsers.Features(owner);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        using var third = new CancellationTokenSource();
        var token = first.Token;
        user.ChangeToken.Returns(_ => new CancellationChangeToken(token));
        ui.Services.AddCascadingValue(_ => user);
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        var nested = TestUsers.Features(owner);
        var configured = false;
        var readable = true;
        var visibility = PaneVisibility.WhenUserHas<ITayOsUser, TestReadFeature>((current, _) =>
        {
            if (!readable)
                throw new InvalidOperationException("Unreadable fixture");
            if (configured)
                current.Features.AddKeyed("test", nested);
            else
                current.Features.RemoveKeyed<ITayOsUser>("test");
            return Task.CompletedTask;
        });
        nested.Features.Set(new TestReadFeature());
        RegisterServices(ui, orchestrator, new FakeTimeProvider(),
            [new OwnerPaneView("today"), new OwnerPaneView("reader", visibility: visibility)]);

        var home = ui.Render<Home>();
        const string reader = "#pane-list a[href='./reader']";
        Assert.Empty(home.FindAll(reader));

        configured = true;
        token = second.Token;
        first.Cancel();
        home.WaitForAssertion(() => Assert.Single(home.FindAll(reader)));

        configured = false;
        token = third.Token;
        second.Cancel();
        home.WaitForAssertion(() => Assert.Empty(home.FindAll(reader)));

        readable = false;
        token = CancellationToken.None;
        third.Cancel();
        home.WaitForAssertion(() => Assert.Single(home.FindAll(reader)));
        Assert.Single(home.FindAll("#pane-list a[href='./today']"));
    }

    [Fact]
    public async Task NoSourceOwnerLandsInSettingsAndStaysThereWhenTodayAppears()
    {
        await using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var user = TestUsers.Features(owner);
        using var first = new CancellationTokenSource();
        var token = first.Token;
        user.ChangeToken.Returns(_ => new CancellationChangeToken(token));
        ui.Services.AddCascadingValue(_ => user);
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        var nested = TestUsers.Features(owner);
        nested.Features.Set(new TestReadFeature());
        var configured = false;
        var read = new TaskCompletionSource();
        var visibility = PaneVisibility.WhenUserHas<ITayOsUser, TestReadFeature>(async (current, _) =>
        {
            await read.Task;
            if (configured)
                current.Features.AddKeyed("test", nested);
        });
        RegisterServices(ui, orchestrator, new FakeTimeProvider(),
            [new OwnerPaneView("today", visibility: visibility), new OwnerPaneView("settings", "Settings", PaneGroup.Manage)]);

        var home = ui.Render<Home>();
        Assert.Empty(home.FindComponents<OwnerPane>());

        await home.InvokeAsync(read.SetResult);
        home.WaitForAssertion(() => Assert.Equal("settings", home.FindComponent<OwnerPane>().Instance.Id));
        Assert.Empty(home.FindAll("#pane-list a[href='./today']"));
        Assert.Equal("Settings", home.Find("#pane-list [aria-current=true]").TextContent.Trim());

        configured = true;
        token = CancellationToken.None;
        first.Cancel();
        home.WaitForAssertion(() => Assert.Single(home.FindAll("#pane-list a[href='./today']")));
        Assert.Equal("settings", home.FindComponent<OwnerPane>().Instance.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HiddenReaderRouteLinksToItsSetupAndToTodayOnlyWhenTodayIsVisible(bool todayVisible)
    {
        await using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        ui.Services.AddCascadingValue(_ => TestUsers.Features(owner));
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        var hidden = new PaneVisibility(UserFeatureRequirement.Never);
        RegisterServices(ui, orchestrator, new FakeTimeProvider(),
        [
            new OwnerPaneView("today", "Today", visibility: todayVisible ? null : hidden),
            new OwnerPaneView("reader", "Reader", visibility: hidden, setup: new("settings")),
            new OwnerPaneView("settings", "Settings", PaneGroup.Manage)
        ]);
        ui.Services.GetRequiredService<NavigationManager>().NavigateTo("reader");

        var home = ui.Render<Home>();

        home.WaitForAssertion(() => Assert.Equal("Reader isn't available yet",
            home.Find("section.pane-unavailable h2").TextContent));
        Assert.Empty(home.FindComponents<OwnerPane>());
        Assert.Empty(home.FindAll("#pane-list a[href='./reader']"));
        var links = home.FindAll("section.pane-unavailable a").Select(link => (link.TextContent, link.GetAttribute("href"))).ToArray();
        Assert.Equal(todayVisible
            ? [("Set up Reader in Settings", "./settings"), ("Back to Today", "./today")]
            : [("Set up Reader in Settings", "./settings")], links);
        Assert.EndsWith("/reader", ui.Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task DashboardRefreshesAtTheFakeDeadlineWithoutAnOwnerSignal()
    {
        await using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var time = new FakeTimeProvider();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        RegisterServices(ui, orchestrator, time);
        var home = ui.Render<Home>();
        await orchestrator.Received(2).GetAllAsync(Arg.Any<CancellationToken>());
        var item = new WorkItemProgress("sample", "mail", "Review", WorkItemStatus.Completed, 100, "Done.",
            time.GetUtcNow(), [], []);
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { item });

        time.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.Empty(home.FindComponent<DashboardShell>().Instance.WorkItems);
        time.Advance(TimeSpan.FromMilliseconds(1));

        home.WaitForAssertion(() => Assert.Same(item, Assert.Single(home.FindComponent<DashboardShell>().Instance.WorkItems)));
        await orchestrator.Received(3).GetAllAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DashboardClearsOwnerStateAndIgnoresObsoleteAuthentication(bool fail)
    {
        await using var ui = new BunitContext();
        var first = Guid.NewGuid();
        var obsolete = Guid.NewGuid();
        var current = Guid.NewGuid();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { Job("first") });
        RegisterServices(ui, orchestrator, new FakeTimeProvider(), [new OwnerPaneView("today"), new OwnerPaneView("workstreams")]);

        var dashboard = ui.Render<CascadingValue<Task<AuthenticationState>>>(parameters => SetAuthentication(parameters, Task.FromResult(Authenticate(first))));
        var shell = dashboard.FindComponent<DashboardShell>();
        Assert.Equal("first", Assert.Single(shell.Instance.WorkItems).Id);
        await FollowAsync(ui, shell, "nav a[href='./queue']");
        Assert.Equal(first, shell.FindComponent<OwnerPane>().Instance.Owner);

        var pending = new TaskCompletionSource<AuthenticationState>();
        dashboard.Render(parameters => SetAuthentication(parameters, pending.Task));
        Assert.Empty(shell.Instance.WorkItems);
        Assert.Empty(shell.FindComponents<OwnerPane>());

        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { Job("current") });
        dashboard.Render(parameters => SetAuthentication(parameters, Task.FromResult(Authenticate(current))));
        Assert.Equal("current", Assert.Single(shell.Instance.WorkItems).Id);
        Assert.Equal(current, shell.FindComponent<OwnerPane>().Instance.Owner);
        Assert.Equal("workstreams", shell.Find("nav [aria-current=true]").TextContent.Trim());

        orchestrator.ClearReceivedCalls();
        await dashboard.InvokeAsync(() =>
        {
            if (fail)
            {
                pending.SetException(new InvalidOperationException("Obsolete authentication failed."));
            }
            else
            {
                pending.SetResult(Authenticate(obsolete));
            }
        });
        await orchestrator.DidNotReceive().GetAllAsync(Arg.Any<CancellationToken>());
        Assert.Equal("current", Assert.Single(shell.Instance.WorkItems).Id);

        dashboard.Render(parameters => SetAuthentication(parameters, Task.FromResult(Authenticate(first))));
        Assert.Equal(first, shell.FindComponent<OwnerPane>().Instance.Owner);
        Assert.Equal("workstreams", shell.Find("nav [aria-current=true]").TextContent.Trim());
    }

    [Fact]
    public async Task DashboardNavigationSwitchesAcrossGroupsWithoutMovingDesktopFocus()
    {
        await using var ui = new BunitContext();
        var navigation = RegisterManagementTestServices(ui);
        var home = ui.Render<Home>();

        Assert.Single(home.FindAll("nav"));
        Assert.Equal(["Today", "Agent activity", "Queue", "Accounts"],
            home.FindAll("#pane-list a").Select(link => link.TextContent.Trim()));
        await FollowAsync(ui, home, "#pane-list a[href='./agent-runs']");
        Assert.Equal("Dashboard", home.Find("h1").TextContent);
        Assert.Equal("Agent runs", home.Find("main [aria-label='Agent activity'] [aria-current=page]").TextContent);

        var sessionsLink = home.Find("main [aria-label='Agent activity'] a:not([aria-current])");
        await home.InvokeAsync(() => navigation.NavigateTo(sessionsLink.GetAttribute("href")!));
        Assert.Equal("Agent activity", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Equal("Copilot sessions", home.Find("main [aria-label='Agent activity'] [aria-current=page]").TextContent);
        Assert.Equal("copilot-sessions", home.FindComponent<OwnerPane>().Instance.Id);
        Assert.Single(home.FindAll("nav"));

        await FollowAsync(ui, home, "#pane-list a[href='./queue']");
        Assert.Equal("Queue", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Empty(home.FindAll("main [aria-label='Agent activity']"));
        Assert.Equal("workstreams", home.FindComponent<OwnerPane>().Instance.Id);

        await FollowAsync(ui, home, "#pane-list a[href='./today']");
        Assert.Equal("today", home.FindComponent<OwnerPane>().Instance.Id);
        Assert.DoesNotContain(ui.JSInterop.Invocations, call => call.Identifier == "Blazor._internal.domWrapper.focus");
    }

    [Theory]
    [InlineData("Retry", "success", "Retry is recorded in Queue.", "success", RetryJobId)]
    [InlineData("Cancel", "success", "Cancellation requested.", "success", OriginalJobId)]
    [InlineData("Retry", "refused", "This job cannot be retried.", "error", null)]
    [InlineData("Cancel", "refused", "This job is no longer cancellable.", "error", null)]
    [InlineData("Retry", "unconfirmed", "The action could not be confirmed. Check the job status before trying again.", "warning", null)]
    public async Task JobActionPublishesAToastInsteadOfInlineStatus(string action, string outcome, string message,
        string severity, string? queueJob)
    {
        await using var ui = new BunitContext();
        ui.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true);
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
        var job = Job(OriginalJobId);
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { job });
        orchestrator.CancelAsync(job.Id, Arg.Any<CancellationToken>()).Returns(outcome == "success");
        orchestrator.RetryAsync(job.Id, Arg.Any<CancellationToken>()).Returns(_ => outcome switch
        {
            "success" => Task.FromResult<WorkItemProgress?>(job with { Id = RetryJobId }),
            "unconfirmed" => Task.FromException<WorkItemProgress?>(new Npgsql.NpgsqlException("Unavailable", new TimeoutException())),
            _ => Task.FromResult<WorkItemProgress?>(null)
        });
        RegisterServices(ui, orchestrator, new FakeTimeProvider(),
            [new OwnerPaneView("today"), new OwnerPaneView("workstreams", "Queue", PaneGroup.Manage)]);
        var home = ui.Render<MainLayout>(p => p.Add(c => c.Body, builder =>
        {
            builder.OpenComponent<Home>(0);
            builder.CloseComponent();
        }));

        await home.FindAll("main button").Single(button => button.TextContent == action).ClickAsync(new());

        Assert.Empty(home.FindAll("p[role=status]"));
        Assert.Equal(message, home.Find($".toast[data-severity='{severity}'] > span").TextContent);
        if (queueJob is not null)
        {
            await home.FindAll(".toast button").Single(button => button.TextContent == "View in Queue").ClickAsync(new());
            Assert.Equal("Dashboard", home.Find("h1").TextContent);
            Assert.Equal("Queue", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
            Assert.Equal(queueJob, home.FindComponent<OwnerPane>().Instance.ItemId);
            Assert.EndsWith($"/queue/jobs/{queueJob}", ui.Services.GetRequiredService<NavigationManager>().Uri);
        }
        else
        {
            Assert.Single(home.FindAll(".toast button"));
        }
    }

    [Theory]
    [InlineData("queue", "workstreams", null)]
    [InlineData("agent-runs", "agent-runs", null)]
    [InlineData("copilot-sessions", "copilot-sessions", null)]
    [InlineData("accounts", "accounts", null)]
    [InlineData("accounts?accounts=cleanup-enabled", "accounts", "cleanup-enabled")]
    public async Task CanonicalManagementLinksOpenTheirPaneOnTheDashboard(string path, string pane, string? accountsOutcome)
    {
        await using var ui = new BunitContext();
        RegisterManagementTestServices(ui).NavigateTo(path);

        var home = ui.Render<Home>();

        Assert.Equal("Dashboard", home.Find("h1").TextContent);
        Assert.Single(home.FindAll("#pane-list [aria-label=Manage] [aria-current=true]"));
        var activePane = home.FindComponent<OwnerPane>().Instance;
        Assert.Equal(pane, activePane.Id);
        Assert.Equal(accountsOutcome, activePane.Context.AccountsOutcome);
    }

    [Fact]
    public async Task TransientJobLookupFailureLeavesTheJobUnavailableForALaterRetry()
    {
        await using var ui = new BunitContext();
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        orchestrator.GetByIdAsync(OriginalJobId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WorkItemProgress?>(new Npgsql.NpgsqlException("Unavailable", new TimeoutException())));
        RegisterServices(ui, orchestrator, new FakeTimeProvider());
        var home = ui.Render<Home>();

        var read = home.FindComponent<OwnerPane>().Instance.Context.ReadJob!;

        Assert.Null(await home.InvokeAsync(() => read(OriginalJobId, default)));
    }

    private static Task FollowAsync<T>(BunitContext ui, IRenderedComponent<T> page, string selector) where T : IComponent =>
        page.InvokeAsync(() => ui.Services.GetRequiredService<NavigationManager>().NavigateTo(page.Find(selector).GetAttribute("href")!));

    private static NavigationManager RegisterManagementTestServices(BunitContext ui)
    {
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
        RegisterServices(ui, orchestrator, new FakeTimeProvider(),
        [
            new OwnerPaneView("today", "Today"),
            new OwnerPaneView("agent-runs", "Agent runs", PaneGroup.Manage, "Agent activity"),
            new OwnerPaneView("copilot-sessions", "Copilot sessions", PaneGroup.Manage, "Agent activity"),
            new OwnerPaneView("workstreams", "Queue", PaneGroup.Manage),
            new OwnerPaneView("accounts", "Accounts", PaneGroup.Manage)
        ]);
        return ui.Services.GetRequiredService<NavigationManager>();
    }

    private static void RegisterServices(BunitContext ui, IAgentOrchestratorService orchestrator, FakeTimeProvider time,
        IPaneView[]? panes = null)
    {
        ui.Services.AddSingleton(orchestrator);
        ui.Services.AddSingleton<TimeProvider>(time);
        ui.AddDashboardShell();
        ui.Services.AddOwnerChanges();
        // Home watches the signed-in user's job changes; the circuit binds that user.
        ui.Services.AddSingleton(TestUsers.User(Guid.NewGuid()));
        ui.Services.AddSingleton(Substitute.For<ISharedCache>());
        ui.Services.AddSingleton(Substitute.For<IJobQueue>());
        ui.Services.AddSingleton(Substitute.For<IJobLogReader>());
        panes ??= [new OwnerPaneView("today")];
        ui.Services.AddSingleton(new PaneViewManager(panes));
        ui.Services.AddSingleton(new PaneRoutes(panes));
    }

    private static AuthenticationState Authenticate(Guid owner) =>
        new(new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], "test")));

    private static void SetAuthentication(ComponentParameterCollectionBuilder<CascadingValue<Task<AuthenticationState>>> parameters,
        Task<AuthenticationState> authentication) =>
        parameters.Add(cascade => cascade.Value, authentication).AddChildContent<Home>();

    private static WorkItemProgress Job(string id) =>
        new(id, "test", "Synthetic job", WorkItemStatus.Completed, 100, "Done.", DateTimeOffset.UnixEpoch, [], []);

    private sealed class TestReadFeature;

    private sealed class OwnerPaneView(string id, string? title = null, PaneGroup group = PaneGroup.Main, string? tabGroup = null,
        PaneVisibility? visibility = null, PaneDestination? setup = null)
        : ControlPaneView<OwnerPane>, IPaneView
    {
        public override string Id => id;
        public override string Title => title ?? id;
        public override string Icon => "";
        public PaneGroup Group => group;
        public string? TabGroup => tabGroup;
        public string RouteSegment => Id == "workstreams" ? "queue" : Id;
        public bool IsDefaultRoute => Id == "today";
        public bool IsSetupLanding => Id == "settings";
        public PaneVisibility Visibility => visibility ?? PaneVisibility.Always;
        public PaneDestination? SetupDestination => setup;
        public IReadOnlyList<PaneDetailRoute> DetailRoutes => Id == "workstreams" ? new TasksPaneView().DetailRoutes : [];
    }

    private sealed class OwnerPane : ControlPane
    {
        [CascadingParameter] private Task<AuthenticationState> Authentication { get; set; } = default!;

        public string? Id => Navigation?.Current.PaneId;
        public string? ItemId => Navigation?.Current.ItemId;
        public Guid? Owner { get; private set; }

        protected override async Task OnInitializedAsync() => Owner = OwnerIdentity.GetOwnerId((await Authentication).User);

        protected override IEnumerable<PaneControl> DescribeControls()
        {
            if (Context.WorkItems.FirstOrDefault() is { } job)
            {
                yield return new PaneButtonControl("retry", PaneRegion.Main, new("Retry", Bind(job, Context.Retry.InvokeAsync)));
                yield return new PaneButtonControl("cancel", PaneRegion.Main, new("Cancel", Bind(job, Context.Cancel.InvokeAsync)));
            }
        }
    }
}
