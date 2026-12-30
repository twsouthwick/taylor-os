using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Layout;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Agents;
using TayOs.Components.Panes.Onboarding;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Workstreams;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Tests.Infrastructure;
using Xunit;
using DashboardHome = TayOs.Components.Pages.Home;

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
            [new OwnerPaneView("today"), new OwnerPaneView("reader", visibility: visibility)], user);

        var home = ui.Render<DashboardHome>();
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
    public async Task NoSourceOwnerStaysOnSetupUntilTheyNavigateAndLosingTheirOnlySourceHidesToday()
    {
        await using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var user = TestUsers.Features(owner);
        var clock = new FakeTimeProvider();
        var changes = new OwnerChanges(clock, NullLogger<OwnerChanges>.Instance);
        user.ChangeToken.Returns(_ => user.Changes.Watch(ChangeTopic.Account()));
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        var configured = false;
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var visibility = TodayVisibility(async () =>
        {
            await read.Task;
            return configured;
        });
        RegisterServices(ui, orchestrator, clock,
            [new OwnerPaneView("today", "Today", visibility: visibility), new OnboardingPaneView(),
                new OwnerPaneView("settings", "Settings", PaneGroup.Manage)], user);
        var providers = Substitute.For<IUserProviders>();
        providers.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
        user.Features.Set(providers);
        user.Features.Set<IUserChanges>(new OwnerUserChanges(owner, changes));
        var navigation = ui.Services.GetRequiredService<NavigationManager>();

        var home = ui.Render<DashboardHome>();
        Assert.Empty(home.FindComponents<OwnerPane>());

        await home.InvokeAsync(read.SetResult);
        home.WaitForAssertion(() => Assert.Equal("Welcome to Taylor OS",
            home.Find("#onboarding-welcome-title").TextContent.Trim()));
        Assert.Empty(home.FindAll("#pane-list a[href='./today']"));
        Assert.Equal("Get started", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Equal("Settings", home.Find("#pane-list a[href='./settings']").TextContent.Trim());

        configured = true;
        changes.Publish(owner, ChangeTopic.Account("fixture"));
        home.WaitForAssertion(() => Assert.Single(home.FindAll("#pane-list a[href='./today']")));
        Assert.Single(home.FindComponents<OnboardingTab>());
        Assert.Equal("Go to Today", home.Find(".onboarding-welcome a[href='./today']").TextContent.Trim());
        Assert.Equal(navigation.BaseUri, navigation.Uri);

        await FollowAsync(ui, home, "#pane-list a[href='./settings']");
        await home.InvokeAsync(() => navigation.NavigateTo("./"));
        Assert.Equal("today", home.FindComponent<OwnerPane>().Instance.Id);
        await FollowAsync(ui, home, "#pane-list a[href='./today']");

        configured = false;
        changes.Publish(owner, ChangeTopic.Account("fixture"));
        home.WaitForAssertion(() => Assert.Equal("Today isn't available yet",
            home.Find("section.pane-unavailable h2").TextContent));
        Assert.Empty(home.FindAll("#pane-list a[href='./today']"));
        Assert.EndsWith("/today", navigation.Uri);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstSavedSourceHidesGetStartedAndLeavesItForTodayOrConnections(bool todayAvailable)
    {
        // Arrange
        await using var onboarding = OnboardingFixture.Start(todayAvailable);
        var initial = onboarding.Home.Find("#pane-list [aria-current=true]").TextContent.Trim();
        onboarding.Configured = true;
        onboarding.Today = todayAvailable;

        // Act
        onboarding.PublishChange();

        // Assert
        Assert.Equal("Get started", initial);
        onboarding.Home.WaitForAssertion(() => Assert.Equal(onboarding.Landing, onboarding.CurrentPane));
        Assert.Empty(onboarding.Home.FindAll(OnboardingFixture.GetStarted));
        Assert.Empty(onboarding.Home.FindComponents<OnboardingTab>());
        Assert.Equal(onboarding.Navigation.BaseUri, onboarding.Navigation.Uri);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGetStartedUrlAfterTheFirstSourceShowsTheLandingPane(bool todayAvailable)
    {
        // Arrange
        await using var onboarding = await OnboardingFixture.StartOnSettingsAsync(todayAvailable);
        var before = onboarding.CurrentPane;

        // Act
        await onboarding.NavigateAsync("./get-started?accounts=connected");

        // Assert
        Assert.Equal("settings", before);
        Assert.Equal(onboarding.Landing, onboarding.CurrentPane);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnavailablePaneLinksBackToTheLandingPane(bool todayAvailable)
    {
        // Arrange
        await using var onboarding = OnboardingFixture.StartConfigured(todayAvailable);

        // Act
        await onboarding.NavigateAsync("./reader");

        // Assert
        onboarding.Home.WaitForAssertion(() => Assert.Equal(todayAvailable
                ? [("Back to Today", "./today")] : new (string, string?)[] { ("Connections", "./connections") },
            onboarding.Home.FindAll("section.pane-unavailable a").Select(link => (link.TextContent, link.GetAttribute("href")))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnreadableSourceSectionKeepsGetStartedHidden(bool todayAvailable)
    {
        // Arrange
        await using var onboarding = await OnboardingFixture.StartOnSettingsAsync(todayAvailable);
        onboarding.Configured = null;
        var renders = onboarding.Home.RenderCount;
        onboarding.PublishChange();
        onboarding.Home.WaitForState(() => onboarding.Home.RenderCount > renders);

        // Act
        await onboarding.NavigateAsync("./");

        // Assert
        onboarding.Home.WaitForAssertion(() => Assert.Equal(onboarding.Landing, onboarding.CurrentPane));
        Assert.Empty(onboarding.Home.FindAll(OnboardingFixture.GetStarted));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LosingTheOnlySourceShowsGetStartedWithoutLeavingTheOpenPane(bool todayAvailable)
    {
        // Arrange
        await using var onboarding = await OnboardingFixture.StartOnSettingsAsync(todayAvailable);
        onboarding.Configured = false;
        onboarding.Today = false;

        // Act
        onboarding.PublishChange();

        // Assert
        onboarding.Home.WaitForAssertion(() => Assert.Single(onboarding.Home.FindAll(OnboardingFixture.GetStarted)));
        Assert.Equal("settings", onboarding.CurrentPane);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASourceThatReturnsHidesGetStartedWithoutLeavingTheOpenPane(bool todayAvailable)
    {
        // Arrange
        await using var onboarding = await OnboardingFixture.StartOnSettingsAsync(todayAvailable);
        onboarding.LoseSource();
        onboarding.Configured = true;

        // Act
        onboarding.PublishChange();

        // Assert
        onboarding.Home.WaitForAssertion(() => Assert.Empty(onboarding.Home.FindAll(OnboardingFixture.GetStarted)));
        Assert.Equal("settings", onboarding.CurrentPane);
        Assert.EndsWith("/settings", onboarding.Navigation.Uri);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStaleGetStartedUrlKeepsItsLinkWorkingOnceGetStartedReturns(bool todayAvailable)
    {
        // Arrange
        await using var onboarding = await OnboardingFixture.StartOnSettingsAsync(todayAvailable);
        onboarding.LoseSource();
        onboarding.Configured = true;
        onboarding.PublishChange();
        onboarding.Home.WaitForAssertion(() => Assert.Empty(onboarding.Home.FindAll(OnboardingFixture.GetStarted)));
        await onboarding.NavigateAsync("./get-started");
        var fallback = onboarding.CurrentPane;
        onboarding.Configured = false;
        onboarding.PublishChange();
        onboarding.Home.WaitForAssertion(() => Assert.Single(onboarding.Home.FindAll(OnboardingFixture.GetStarted)));

        // Act
        await onboarding.Home.Find(OnboardingFixture.GetStarted).ClickAsync(new());

        // Assert
        Assert.Equal(ConnectionRoutes.PaneId, fallback);
        onboarding.Home.WaitForAssertion(() => Assert.Single(onboarding.Home.FindComponents<OnboardingTab>()));
        Assert.EndsWith("/get-started", onboarding.Navigation.Uri);
    }

    /// <summary>
    /// Home with Get started, an optional Today, a Reader that never shows and two Manage panes. A test changes whether
    /// a source is saved, readable or Today has one, then publishes an account change.
    /// </summary>
    private sealed class OnboardingFixture : IAsyncDisposable
    {
        public const string GetStarted = "#pane-list a[href='./get-started']";

        private readonly BunitContext _ui = new();
        private readonly Guid _owner = Guid.NewGuid();
        private readonly OwnerChanges _changes = new(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);

        private OnboardingFixture(bool todayAvailable)
        {
            Landing = todayAvailable ? "today" : ConnectionRoutes.PaneId;
            var user = TestUsers.Features(_owner);
            user.ChangeToken.Returns(_ => user.Changes.Watch(ChangeTopic.Account()));
            _ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, _owner.ToString()));
            var orchestrator = Substitute.For<IAgentOrchestratorService>();
            orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
            var section = new SourceSection(() => Configured is { } value
                ? Task.FromResult(value) : Task.FromException<bool>(new InvalidOperationException("Unreadable fixture")));
            RegisterServices(_ui, orchestrator, new FakeTimeProvider(),
                [new OwnerPaneView("today", "Today", visibility: TodayVisibility(() => Task.FromResult(Today))),
                    new OnboardingPaneView([section]),
                    new OwnerPaneView("reader", "Reader", visibility: new(UserFeatureRequirement.Never)),
                    new OwnerPaneView(ConnectionRoutes.PaneId, "Connections", PaneGroup.Manage),
                    new OwnerPaneView("settings", "Settings", PaneGroup.Manage)], user);
            var providers = Substitute.For<IUserProviders>();
            providers.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
            user.Features.Set(providers);
            user.Features.Set<IUserChanges>(new OwnerUserChanges(_owner, _changes));
            Navigation = _ui.Services.GetRequiredService<NavigationManager>();
        }

        /// <summary>Whether a source section has a saved source, or <see langword="null"/> when it can't be read.</summary>
        public bool? Configured { get; set; } = false;

        public bool Today { get; set; }

        /// <summary>The pane Home shows once a source is saved.</summary>
        public string Landing { get; }

        public NavigationManager Navigation { get; }

        public IRenderedComponent<DashboardHome> Home { get; private set; } = null!;

        public string? CurrentPane => Home.FindComponent<OwnerPane>().Instance.Id;

        /// <summary>Renders Home before any source is saved, so it opens on Get started.</summary>
        public static OnboardingFixture Start(bool todayAvailable)
        {
            var fixture = new OnboardingFixture(todayAvailable);
            fixture.Home = fixture._ui.Render<DashboardHome>();
            fixture.Home.WaitForAssertion(() => Assert.Single(fixture.Home.FindComponents<OnboardingTab>()));
            return fixture;
        }

        /// <summary>Saves the first source and waits for Home to leave Get started for the landing pane.</summary>
        public static OnboardingFixture StartConfigured(bool todayAvailable)
        {
            var fixture = Start(todayAvailable);
            fixture.Configured = true;
            fixture.Today = todayAvailable;
            fixture.PublishChange();
            fixture.Home.WaitForAssertion(() => Assert.Equal(fixture.Landing, fixture.CurrentPane));
            return fixture;
        }

        /// <summary>Saves the first source and opens Settings.</summary>
        public static async Task<OnboardingFixture> StartOnSettingsAsync(bool todayAvailable)
        {
            var fixture = StartConfigured(todayAvailable);
            await FollowAsync(fixture._ui, fixture.Home, "#pane-list a[href='./settings']");
            return fixture;
        }

        /// <summary>Removes the only source and waits for Get started to return.</summary>
        public void LoseSource()
        {
            Configured = false;
            Today = false;
            PublishChange();
            Home.WaitForAssertion(() => Assert.Single(Home.FindAll(GetStarted)));
        }

        public void PublishChange() => _changes.Publish(_owner, ChangeTopic.Account("fixture"));

        public Task NavigateAsync(string uri) => Home.InvokeAsync(() => Navigation.NavigateTo(uri));

        public ValueTask DisposeAsync() => _ui.DisposeAsync();
    }

    [Fact]
    public async Task GetStartedLeavesWhenALaterSectionConfirmsASourceAfterAnEarlierReadFails()
    {
        var view = new OnboardingPaneView([
            new SourceSection(() => Task.FromException<bool>(new InvalidOperationException("Unreadable fixture"))),
            new SourceSection(() => Task.FromResult(true))]);

        var visibility = await new PaneViewManager([view]).ReadVisibilityAsync(TestUsers.Features(Guid.NewGuid()),
            Substitute.For<IPaneFailures>(), NullLogger.Instance, null, default);

        Assert.Contains("get-started", visibility.HiddenPanes);
    }

    [Fact]
    public async Task FailedTodayRequirementKeepsTheLinkButDoesNotMakeTodayTheDefault()
    {
        await using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        var visibility = TodayVisibility(() => Task.FromException<bool>(new InvalidOperationException("Unreadable fixture")));
        RegisterServices(ui, orchestrator, new FakeTimeProvider(),
            [new OwnerPaneView("today", "Today", visibility: visibility), new OwnerPaneView("get-started", "Get started"),
                new OwnerPaneView("settings", "Settings", PaneGroup.Manage)],
            TestUsers.Features(owner));

        var home = ui.Render<DashboardHome>();
        Assert.Equal("get-started", home.FindComponent<OwnerPane>().Instance.Id);
        Assert.Equal("Get started", home.Find("#pane-list [aria-current=true]").TextContent.Trim());

        await FollowAsync(ui, home, "#pane-list a[href='./today']");
        Assert.Equal("today", home.FindComponent<OwnerPane>().Instance.Id);
        await home.InvokeAsync(() => ui.Services.GetRequiredService<NavigationManager>().NavigateTo("./"));
        Assert.Equal("get-started", home.FindComponent<OwnerPane>().Instance.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HiddenReaderRouteLinksToItsSetupAndToTodayOnlyWhenTodayIsVisible(bool todayVisible)
    {
        await using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        var hidden = new PaneVisibility(UserFeatureRequirement.Never);
        RegisterServices(ui, orchestrator, new FakeTimeProvider(),
        [
            new OwnerPaneView("today", "Today", visibility: todayVisible ? null : hidden),
            new OwnerPaneView("reader", "Reader", visibility: hidden, setup: new("settings")),
            new OwnerPaneView("settings", "Settings", PaneGroup.Manage)
        ], TestUsers.Features(owner));
        ui.Services.GetRequiredService<NavigationManager>().NavigateTo("reader");

        var home = ui.Render<DashboardHome>();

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
        // Arrange
        await using var ui = new BunitContext();
        var owner = Guid.NewGuid();
        var time = new FakeTimeProvider();
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        var initial = Job("initial");
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { initial });
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        RegisterServices(ui, orchestrator, time);
        var home = ui.Render<DashboardHome>();
        var item = Job("updated");
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { item });

        // Act
        await home.InvokeAsync(() => time.Advance(TimeSpan.FromMilliseconds(4999)));
        var beforeDeadline = home.FindComponent<DashboardShell>().Instance.WorkItems;
        await home.InvokeAsync(() => time.Advance(TimeSpan.FromMilliseconds(1)));

        // Assert
        Assert.Same(initial, Assert.Single(beforeDeadline));
        home.WaitForAssertion(() => Assert.Same(item, Assert.Single(home.FindComponent<DashboardShell>().Instance.WorkItems)));
    }

    [Fact]
    public async Task DashboardClearsOwnerStateAndRefusesActionsCapturedForThePreviousUser()
    {
        await using var ui = new BunitContext();
        var firstJobs = Substitute.For<IAgentOrchestratorService>();
        var currentJobs = Substitute.For<IAgentOrchestratorService>();
        var firstJob = Job("first");
        firstJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { firstJob });
        currentJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { Job("current") });
        var first = TestUsers.Features(Guid.NewGuid());
        var current = TestUsers.Features(Guid.NewGuid());
        var time = new FakeTimeProvider();
        SeedJobs(first, firstJobs, time);
        SeedJobs(current, currentJobs, time);
        RegisterServices(ui, null, time, [new OwnerPaneView("today"), new OwnerPaneView("workstreams")]);

        var dashboard = ui.Render<CascadingValue<ITayOsUser?>>(parameters => SetUser(parameters, first));
        var shell = dashboard.FindComponent<DashboardShell>();
        Assert.Equal("first", Assert.Single(shell.Instance.WorkItems).Id);
        await FollowAsync(ui, shell, "nav a[href='./queue']");
        Assert.Equal(first.Id, shell.FindComponent<OwnerPane>().Instance.Owner);
        var staleRetry = shell.FindComponent<OwnerPane>().Instance.Context.Retry;

        dashboard.Render(parameters => SetUser(parameters, null));
        Assert.Empty(shell.Instance.WorkItems);
        Assert.Empty(shell.FindComponents<OwnerPane>());

        dashboard.Render(parameters => SetUser(parameters, current));
        Assert.Equal("current", Assert.Single(shell.Instance.WorkItems).Id);
        Assert.Equal(current.Id, shell.FindComponent<OwnerPane>().Instance.Owner);
        Assert.Equal("workstreams", shell.Find("nav [aria-current=true]").TextContent.Trim());

        await dashboard.InvokeAsync(() => staleRetry.InvokeAsync(firstJob));
        await firstJobs.DidNotReceiveWithAnyArgs().RetryAsync(default!, default);
        await currentJobs.DidNotReceiveWithAnyArgs().RetryAsync(default!, default);
        Assert.Equal("current", Assert.Single(shell.Instance.WorkItems).Id);

        dashboard.Render(parameters => SetUser(parameters, first));
        Assert.Equal(first.Id, shell.FindComponent<OwnerPane>().Instance.Owner);
        Assert.Equal("workstreams", shell.Find("nav [aria-current=true]").TextContent.Trim());
    }

    [Fact]
    public async Task DashboardNavigationSwitchesAcrossGroupsWithoutMovingDesktopFocus()
    {
        await using var ui = new BunitContext();
        var navigation = RegisterManagementTestServices(ui);
        var home = ui.Render<DashboardHome>();

        Assert.Single(home.FindAll("nav"));
        Assert.Equal(["Today", "Agents", "Queue", "Connections", "Pages", "Settings"],
            home.FindAll("#pane-list a").Select(link => link.TextContent.Trim()));
        await FollowAsync(ui, home, "#pane-list [aria-label=Manage] a[href='./agents']");
        Assert.Equal("Dashboard", home.Find("h1").TextContent);
        Assert.Equal("Activity", home.Find("main [aria-label='Agents sections'] [aria-current=page]").TextContent);

        await home.Find("main [aria-label='Agents sections'] button:last-child").ClickAsync(new());
        Assert.EndsWith("/agents/schedules", navigation.Uri);
        Assert.Equal("Agents", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Equal("Schedules", home.Find("main [aria-label='Agents sections'] [aria-current=page]").TextContent);

        await FollowAsync(ui, home, "#pane-list a[href='./queue']");
        Assert.Equal("Queue", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Empty(home.FindAll("main [aria-label='Agents sections']"));
        Assert.Equal("workstreams", home.FindComponent<OwnerPane>().Instance.Id);

        await FollowAsync(ui, home, "#pane-list a[href='./connections']");
        Assert.Equal("Connections", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Equal(ConnectionRoutes.PaneId, home.FindComponent<OwnerPane>().Instance.Id);

        await FollowAsync(ui, home, "#pane-list a[href='./pages']");
        Assert.Equal("Pages", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.EndsWith("/pages", navigation.Uri);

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
        // Arrange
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
        ui.Renderer.SetRendererInfo(new RendererInfo("Server", isInteractive: true));
        var home = ui.Render<MainLayout>(p => p.Add(c => c.Body, builder =>
        {
            builder.OpenComponent<DashboardHome>(0);
            builder.CloseComponent();
        }));

        // Act
        await home.FindAll("main button").Single(button => button.TextContent == action).ClickAsync(new());

        // Assert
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
    [InlineData("settings", "settings", null)]
    [InlineData("settings?accounts=cleanup-enabled", "settings", "cleanup-enabled")]
    [InlineData("connections", "connections", null)]
    [InlineData("connections/accounts?accounts=removed-google", "connections", "removed-google")]
    [InlineData("pages", "pages", null)]
    [InlineData("manage", "connections", null)]
    [InlineData("settings/connections/accounts/work?accounts=connected", "connections", "connected")]
    [InlineData("settings/pages", "pages", null)]
    public async Task ManagementLinksOpenTheirPaneOnTheDashboard(string path, string pane, string? accountsOutcome)
    {
        await using var ui = new BunitContext();
        RegisterManagementTestServices(ui).NavigateTo(path);

        var home = ui.Render<DashboardHome>();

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
        var home = ui.Render<DashboardHome>();

        var read = home.FindComponent<OwnerPane>().Instance.Context.ReadJob!;

        Assert.Null(await home.InvokeAsync(() => read(OriginalJobId, default)));
    }

    private static Task FollowAsync<T>(BunitContext ui, IRenderedComponent<T> page, string selector) where T : IComponent =>
        page.InvokeAsync(() => ui.Services.GetRequiredService<NavigationManager>().NavigateTo(page.Find(selector).GetAttribute("href")!));

    private static NavigationManager RegisterManagementTestServices(BunitContext ui)
    {
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        var user = TestUsers.Features(Guid.NewGuid());
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, user.Id.ToString()));
        var agents = Substitute.For<IUserAgents>();
        agents.History.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        agents.Schedules.LoadAsync(Arg.Any<CancellationToken>()).Returns(new AgentSchedulesPage([], [], [], null));
        var sessions = Substitute.For<ICopilotSessionsPaneSource>();
        sessions.ListAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<CopilotSessionSummary>());
        user.Features.Set(agents);
        user.Features.Set(OwnerAgentWork.Instance);
        user.Features.Set(sessions);
        RegisterServices(ui, orchestrator, new FakeTimeProvider(),
        [
            new OwnerPaneView("today", "Today"),
            new AgentsPaneView(),
            new OwnerPaneView("workstreams", "Queue", PaneGroup.Manage),
            new OwnerPaneView(ConnectionRoutes.PaneId, "Connections", PaneGroup.Manage),
            new OwnerPaneView(PagesPaneView.PaneId, "Pages", PaneGroup.Manage),
            new OwnerPaneView("settings", "Settings", PaneGroup.Manage)
        ], user);
        return ui.Services.GetRequiredService<NavigationManager>();
    }

    private static void RegisterServices(BunitContext ui, IAgentOrchestratorService? orchestrator, FakeTimeProvider time,
        IPaneView[]? panes = null, ITayOsUser? user = null)
    {
        if (orchestrator is not null)
        {
            user ??= TestUsers.Features(Guid.NewGuid());
            SeedJobs(user, orchestrator, time);
            ui.Services.AddCascadingValue(_ => user);
        }
        ui.Services.AddSingleton<TimeProvider>(time);
        ui.AddDashboardShell();
        ui.Services.AddSingleton(Substitute.For<ISharedCache>());
        panes ??= [new OwnerPaneView("today")];
        ui.Services.AddSingleton(new PaneViewManager(panes));
        ui.Services.AddSingleton(new PaneRoutes(panes));
    }

    private static void SeedJobs(ITayOsUser user, IAgentOrchestratorService jobs, TimeProvider clock)
    {
        user.Features.Set(jobs);
        user.Features.Set<IUserChanges>(new OwnerUserChanges(user.Id, new OwnerChanges(clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance)));
    }

    private static void SetUser(ComponentParameterCollectionBuilder<CascadingValue<ITayOsUser?>> parameters, ITayOsUser? user) =>
        parameters.Add(cascade => cascade.Value, user).AddChildContent<DashboardHome>();

    private static WorkItemProgress Job(string id) =>
        new(id, "test", "Synthetic job", WorkItemStatus.Completed, 100, "Done.", DateTimeOffset.UnixEpoch, [], []);

    private sealed class TestReadFeature;

    private static PaneVisibility TodayVisibility(Func<Task<bool>> read) => new TodayPaneView([new TestTodaySource(read)]).Visibility;

    private sealed class TestTodaySource(Func<Task<bool>> read) : ITodaySourceRequirement
    {
        public Task<bool> HasSourceAsync(ITayOsUser user, CancellationToken ct) => read();
    }

    private sealed class SourceSection(Func<Task<bool>> read) : SettingsSectionView<OwnerPane>
    {
        public override string Id => "sources";
        public override string Title => "Sources";
        public override string Icon => "";
        public override UserFeatureRequirement ConfiguredWhen { get; } = UserFeatureRequirement.Any([(_, _) => read()]);
    }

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
        public bool IsSetupLanding => Id == "get-started";
        public PaneVisibility Visibility => visibility ?? PaneVisibility.Always;
        public PaneDestination? SetupDestination => setup;
        public IReadOnlyList<PaneDetailRoute> DetailRoutes => Id switch
        {
            "workstreams" => new TasksPaneView().DetailRoutes,
            ConnectionRoutes.PaneId => new TayOs.Components.Panes.Settings.ConnectionsPaneView().DetailRoutes,
            PagesPaneView.PaneId => new PagesPaneView().DetailRoutes,
            _ => [],
        };
    }

    private sealed class OwnerPane : ControlPane
    {
        public string? Id => Navigation?.Current.PaneId;
        public string? ItemId => Navigation?.Current.ItemId;
        public Guid? Owner => User?.Id;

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
