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
    public async Task AReaderWithoutItsFeatureStartsHidden()
    {
        // Arrange
        await using var reader = new ReaderVisibilityFixture();

        // Act
        reader.Render();

        // Assert
        Assert.Empty(reader.Home.FindAll(ReaderVisibilityFixture.Link));
    }

    [Fact]
    public async Task DashboardShowsAPaneOnceARefreshAddsItsFeature()
    {
        // Arrange
        await using var reader = new ReaderVisibilityFixture();
        reader.Render();
        reader.Configured = true;

        // Act
        reader.Refresh();

        // Assert
        reader.Home.WaitForAssertion(() => Assert.Single(reader.Home.FindAll(ReaderVisibilityFixture.Link)));
    }

    [Fact]
    public async Task DashboardHidesAPaneAgainOnceARefreshRemovesItsFeature()
    {
        // Arrange
        await using var reader = new ReaderVisibilityFixture();
        reader.Render();
        reader.Configured = true;
        reader.Refresh();
        reader.Home.WaitForState(() => reader.Home.FindAll(ReaderVisibilityFixture.Link).Count == 1);
        reader.Configured = false;

        // Act
        reader.Refresh();

        // Assert
        reader.Home.WaitForAssertion(() => Assert.Empty(reader.Home.FindAll(ReaderVisibilityFixture.Link)));
    }

    [Fact]
    public async Task DashboardReevaluatesVisibilityFromRefreshedFeaturesAndKeepsUnreadablePanesVisible()
    {
        // Arrange
        await using var reader = new ReaderVisibilityFixture();
        reader.Render();
        reader.Configured = true;
        reader.Refresh();
        reader.Home.WaitForState(() => reader.Home.FindAll(ReaderVisibilityFixture.Link).Count == 1);
        reader.Configured = false;
        reader.Refresh();
        reader.Home.WaitForState(() => reader.Home.FindAll(ReaderVisibilityFixture.Link).Count == 0);
        reader.Readable = false;

        // Act
        reader.Refresh();

        // Assert
        reader.Home.WaitForAssertion(() => Assert.Single(reader.Home.FindAll(ReaderVisibilityFixture.Link)));
        Assert.Single(reader.Home.FindAll("#pane-list a[href='./today']"));
    }

    /// <summary>Home with Today and a Reader shown only when the user has a nested feature that a refresh can add.</summary>
    private sealed class ReaderVisibilityFixture : IAsyncDisposable
    {
        public const string Link = "#pane-list a[href='./reader']";

        private readonly BunitContext _ui = new();
        private readonly List<CancellationTokenSource> _signalled = [];
        private CancellationTokenSource _change = new();

        public ReaderVisibilityFixture()
        {
            var owner = Guid.NewGuid();
            var user = TestUsers.Features(owner);
            user.ChangeToken.Returns(_ => new CancellationChangeToken(_change.Token));
            _ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
            var orchestrator = Substitute.For<IAgentOrchestratorService>();
            orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
            var nested = TestUsers.Features(owner);
            var visibility = PaneVisibility.WhenUserHas<ITayOsUser, TestReadFeature>((current, _) =>
            {
                if (!Readable)
                    throw new InvalidOperationException("Unreadable fixture");
                if (Configured)
                    current.Features.AddKeyed("test", nested);
                else
                    current.Features.RemoveKeyed<ITayOsUser>("test");
                return Task.CompletedTask;
            });
            nested.Features.Set(new TestReadFeature());
            RegisterServices(_ui, orchestrator, new FakeTimeProvider(),
                [new OwnerPaneView("today"), new OwnerPaneView("reader", visibility: visibility)], user);
        }

        public bool Configured { get; set; }

        public bool Readable { get; set; } = true;

        public IRenderedComponent<DashboardHome> Home { get; private set; } = null!;

        public void Render() => Home = _ui.Render<DashboardHome>();

        /// <summary>Signals the user's change token so Home reads its features again.</summary>
        public void Refresh()
        {
            var previous = _change;
            _change = new CancellationTokenSource();
            _signalled.Add(previous);
            previous.Cancel();
        }

        public async ValueTask DisposeAsync()
        {
            await _ui.DisposeAsync();
            foreach (var change in _signalled.Append(_change))
                change.Dispose();
        }
    }

    [Fact]
    public async Task HomeWaitsForTodayVisibilityBeforeOpeningAPane()
    {
        // Arrange
        await using var setup = new TodaySetupFixture();

        // Act
        setup.Render();

        // Assert
        Assert.Empty(setup.Home.FindComponents<OwnerPane>());
    }

    [Fact]
    public async Task NoSourceOwnerOpensOnGetStarted()
    {
        // Arrange
        await using var setup = new TodaySetupFixture();
        setup.Render();

        // Act
        await setup.CompleteReadAsync();

        // Assert
        setup.Home.WaitForAssertion(() => Assert.Equal("Welcome to Taylor OS",
            setup.Home.Find("#onboarding-welcome-title").TextContent.Trim()));
        Assert.Empty(setup.Home.FindAll(TodaySetupFixture.TodayLink));
        Assert.Equal("Get started", setup.Home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Equal("Settings", setup.Home.Find("#pane-list a[href='./settings']").TextContent.Trim());
    }

    [Fact]
    public async Task NoSourceOwnerStaysOnSetupUntilTheyNavigateAndLosingTheirOnlySourceHidesToday()
    {
        // Arrange
        await using var setup = await TodaySetupFixture.StartAsync();
        setup.Configured = true;

        // Act
        setup.PublishChange();

        // Assert
        setup.Home.WaitForAssertion(() => Assert.Single(setup.Home.FindAll(TodaySetupFixture.TodayLink)));
        Assert.Single(setup.Home.FindComponents<OnboardingTab>());
        Assert.Equal("Go to Today", setup.Home.Find(".onboarding-welcome a[href='./today']").TextContent.Trim());
        Assert.Equal(setup.Navigation.BaseUri, setup.Navigation.Uri);
    }

    [Fact]
    public async Task TheRootOpensTodayOnceASourceIsSaved()
    {
        // Arrange
        await using var setup = await TodaySetupFixture.StartConfiguredAsync();
        await FollowAsync(setup.Ui, setup.Home, "#pane-list a[href='./settings']");

        // Act
        await setup.Home.InvokeAsync(() => setup.Navigation.NavigateTo("./"));

        // Assert
        Assert.Equal("today", setup.Home.FindComponent<OwnerPane>().Instance.Id);
    }

    [Fact]
    public async Task LosingTheOnlySourceHidesTodayWithoutLeavingIt()
    {
        // Arrange
        await using var setup = await TodaySetupFixture.StartConfiguredAsync();
        await FollowAsync(setup.Ui, setup.Home, TodaySetupFixture.TodayLink);
        setup.Configured = false;

        // Act
        setup.PublishChange();

        // Assert
        setup.Home.WaitForAssertion(() => Assert.Equal("Today isn't available yet",
            setup.Home.Find("section.pane-unavailable h2").TextContent));
        Assert.Empty(setup.Home.FindAll(TodaySetupFixture.TodayLink));
        Assert.EndsWith("/today", setup.Navigation.Uri);
    }

    /// <summary>
    /// Home with Today, Get started and Settings, where Today's source read waits on a gate. A test completes the read,
    /// changes whether a source is saved and publishes an account change.
    /// </summary>
    private sealed class TodaySetupFixture : IAsyncDisposable
    {
        public const string TodayLink = "#pane-list a[href='./today']";

        private readonly Guid _owner = Guid.NewGuid();
        private readonly OwnerChanges _changes = new(new FakeTimeProvider(), NullLogger<OwnerChanges>.Instance);
        private readonly TaskCompletionSource _read = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TodaySetupFixture()
        {
            var user = TestUsers.Features(_owner);
            user.ChangeToken.Returns(_ => user.Changes.Watch(ChangeTopic.Account()));
            Ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, _owner.ToString()));
            var orchestrator = Substitute.For<IAgentOrchestratorService>();
            orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
            var visibility = TodayVisibility(async () =>
            {
                await _read.Task;
                return Configured;
            });
            RegisterServices(Ui, orchestrator, new FakeTimeProvider(),
                [new OwnerPaneView("today", "Today", visibility: visibility), new OnboardingPaneView(),
                    new OwnerPaneView("settings", "Settings", PaneGroup.Manage)], user);
            var providers = Substitute.For<IUserProviders>();
            providers.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
            user.Features.Set(providers);
            user.Features.Set<IUserChanges>(new OwnerUserChanges(_owner, _changes));
            Navigation = Ui.Services.GetRequiredService<NavigationManager>();
        }

        public BunitContext Ui { get; } = new();

        public bool Configured { get; set; }

        public NavigationManager Navigation { get; }

        public IRenderedComponent<DashboardHome> Home { get; private set; } = null!;

        /// <summary>Renders Home, completes the source read and waits for Get started.</summary>
        public static async Task<TodaySetupFixture> StartAsync()
        {
            var fixture = new TodaySetupFixture();
            fixture.Render();
            await fixture.CompleteReadAsync();
            fixture.Home.WaitForState(() => fixture.Home.FindAll("#onboarding-welcome-title").Count == 1);
            return fixture;
        }

        /// <summary>Starts on Get started, then saves a source and waits for the Today link.</summary>
        public static async Task<TodaySetupFixture> StartConfiguredAsync()
        {
            var fixture = await StartAsync();
            fixture.Configured = true;
            fixture.PublishChange();
            fixture.Home.WaitForState(() => fixture.Home.FindAll(TodayLink).Count == 1);
            return fixture;
        }

        public void Render() => Home = Ui.Render<DashboardHome>();

        public Task CompleteReadAsync() => Home.InvokeAsync(_read.SetResult);

        public void PublishChange() => _changes.Publish(_owner, ChangeTopic.Account("fixture"));

        public ValueTask DisposeAsync() => Ui.DisposeAsync();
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
        onboarding.Home.WaitForState(() => onboarding.Home.FindAll(OnboardingFixture.GetStarted).Count == 0);
        await onboarding.NavigateAsync("./get-started");
        var fallback = onboarding.CurrentPane;
        onboarding.Configured = false;
        onboarding.PublishChange();
        onboarding.Home.WaitForState(() => onboarding.Home.FindAll(OnboardingFixture.GetStarted).Count == 1);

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
            fixture.Home.WaitForState(() => fixture.Home.FindComponents<OnboardingTab>().Count == 1);
            return fixture;
        }

        /// <summary>Saves the first source and waits for Home to leave Get started for the landing pane.</summary>
        public static OnboardingFixture StartConfigured(bool todayAvailable)
        {
            var fixture = Start(todayAvailable);
            fixture.Configured = true;
            fixture.Today = todayAvailable;
            fixture.PublishChange();
            fixture.Home.WaitForState(() => fixture.CurrentPane == fixture.Landing);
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
            Home.WaitForState(() => Home.FindAll(GetStarted).Count == 1);
        }

        public void PublishChange() => _changes.Publish(_owner, ChangeTopic.Account("fixture"));

        public Task NavigateAsync(string uri) => Home.InvokeAsync(() => Navigation.NavigateTo(uri));

        public ValueTask DisposeAsync() => _ui.DisposeAsync();
    }

    [Fact]
    public async Task GetStartedLeavesWhenALaterSectionConfirmsASourceAfterAnEarlierReadFails()
    {
        // Arrange
        var view = new OnboardingPaneView([
            new SourceSection(() => Task.FromException<bool>(new InvalidOperationException("Unreadable fixture"))),
            new SourceSection(() => Task.FromResult(true))]);

        // Act
        var visibility = await new PaneViewManager([view]).ReadVisibilityAsync(TestUsers.Features(Guid.NewGuid()),
            Substitute.For<IPaneFailures>(), NullLogger.Instance, null, default);

        // Assert
        Assert.Contains("get-started", visibility.HiddenPanes);
    }

    [Fact]
    public async Task FailedTodayRequirementKeepsTheLinkButDoesNotMakeTodayTheDefault()
    {
        // Arrange
        await using var ui = new BunitContext();
        RegisterFailedTodayServices(ui);

        // Act
        var home = ui.Render<DashboardHome>();

        // Assert
        Assert.Equal("get-started", home.FindComponent<OwnerPane>().Instance.Id);
        Assert.Equal("Get started", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
    }

    [Fact]
    public async Task TheTodayLinkStillOpensTodayWhenItsRequirementFails()
    {
        // Arrange
        await using var ui = new BunitContext();
        RegisterFailedTodayServices(ui);
        var home = ui.Render<DashboardHome>();

        // Act
        await FollowAsync(ui, home, "#pane-list a[href='./today']");

        // Assert
        Assert.Equal("today", home.FindComponent<OwnerPane>().Instance.Id);
    }

    [Fact]
    public async Task TheRootReturnsToGetStartedAfterOpeningTodayWhenItsRequirementFails()
    {
        // Arrange
        await using var ui = new BunitContext();
        RegisterFailedTodayServices(ui);
        var home = ui.Render<DashboardHome>();
        await FollowAsync(ui, home, "#pane-list a[href='./today']");

        // Act
        await home.InvokeAsync(() => ui.Services.GetRequiredService<NavigationManager>().NavigateTo("./"));

        // Assert
        Assert.Equal("get-started", home.FindComponent<OwnerPane>().Instance.Id);
    }

    private static void RegisterFailedTodayServices(BunitContext ui)
    {
        var owner = Guid.NewGuid();
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        var visibility = TodayVisibility(() => Task.FromException<bool>(new InvalidOperationException("Unreadable fixture")));
        RegisterServices(ui, orchestrator, new FakeTimeProvider(),
            [new OwnerPaneView("today", "Today", visibility: visibility), new OwnerPaneView("get-started", "Get started"),
                new OwnerPaneView("settings", "Settings", PaneGroup.Manage)],
            TestUsers.Features(owner));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HiddenReaderRouteLinksToItsSetupAndToTodayOnlyWhenTodayIsVisible(bool todayVisible)
    {
        // Arrange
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

        // Act
        var home = ui.Render<DashboardHome>();

        // Assert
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
    public async Task DashboardShowsTheSignedInOwnersJobs()
    {
        // Arrange
        await using var owners = new OwnerSwitchFixture();

        // Act
        owners.SignIn(owners.First);

        // Assert
        Assert.Equal("first", Assert.Single(owners.Shell.Instance.WorkItems).Id);
    }

    [Fact]
    public async Task AnOpenedPaneBelongsToTheSignedInOwner()
    {
        // Arrange
        await using var owners = new OwnerSwitchFixture();
        owners.SignIn(owners.First);

        // Act
        await owners.OpenQueueAsync();

        // Assert
        Assert.Equal(owners.First.Id, owners.Shell.FindComponent<OwnerPane>().Instance.Owner);
    }

    [Fact]
    public async Task SigningOutClearsOwnerState()
    {
        // Arrange
        await using var owners = new OwnerSwitchFixture();
        owners.SignIn(owners.First);
        await owners.OpenQueueAsync();

        // Act
        owners.SignIn(null);

        // Assert
        Assert.Empty(owners.Shell.Instance.WorkItems);
        Assert.Empty(owners.Shell.FindComponents<OwnerPane>());
    }

    [Fact]
    public async Task ANewOwnerGetsTheirOwnStateOnTheOpenPane()
    {
        // Arrange
        await using var owners = new OwnerSwitchFixture();
        owners.SignIn(owners.First);
        await owners.OpenQueueAsync();
        owners.SignIn(null);

        // Act
        owners.SignIn(owners.Current);

        // Assert
        Assert.Equal("current", Assert.Single(owners.Shell.Instance.WorkItems).Id);
        Assert.Equal(owners.Current.Id, owners.Shell.FindComponent<OwnerPane>().Instance.Owner);
        Assert.Equal("workstreams", owners.Shell.Find("nav [aria-current=true]").TextContent.Trim());
    }

    [Fact]
    public async Task DashboardClearsOwnerStateAndRefusesActionsCapturedForThePreviousUser()
    {
        // Arrange
        await using var owners = new OwnerSwitchFixture();
        owners.SignIn(owners.First);
        await owners.OpenQueueAsync();
        var staleRetry = owners.Shell.FindComponent<OwnerPane>().Instance.Context.Retry;
        owners.SignIn(null);
        owners.SignIn(owners.Current);

        // Act
        await owners.Dashboard.InvokeAsync(() => staleRetry.InvokeAsync(owners.FirstJob));

        // Assert
        await owners.FirstJobs.DidNotReceiveWithAnyArgs().RetryAsync(default!, default);
        await owners.CurrentJobs.DidNotReceiveWithAnyArgs().RetryAsync(default!, default);
        Assert.Equal("current", Assert.Single(owners.Shell.Instance.WorkItems).Id);
    }

    [Fact]
    public async Task AReturningOwnerGetsTheirOwnStateOnTheOpenPane()
    {
        // Arrange
        await using var owners = new OwnerSwitchFixture();
        owners.SignIn(owners.First);
        await owners.OpenQueueAsync();
        owners.SignIn(null);
        owners.SignIn(owners.Current);

        // Act
        owners.SignIn(owners.First);

        // Assert
        Assert.Equal(owners.First.Id, owners.Shell.FindComponent<OwnerPane>().Instance.Owner);
        Assert.Equal("workstreams", owners.Shell.Find("nav [aria-current=true]").TextContent.Trim());
    }

    /// <summary>A dashboard whose cascaded user a test switches between two owners with their own job queues.</summary>
    private sealed class OwnerSwitchFixture : IAsyncDisposable
    {
        private readonly BunitContext _ui = new();

        public OwnerSwitchFixture()
        {
            FirstJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { FirstJob });
            CurrentJobs.GetAllAsync(Arg.Any<CancellationToken>()).Returns(new[] { Job("current") });
            var time = new FakeTimeProvider();
            SeedJobs(First, FirstJobs, time);
            SeedJobs(Current, CurrentJobs, time);
            RegisterServices(_ui, null, time, [new OwnerPaneView("today"), new OwnerPaneView("workstreams")]);
        }

        public IAgentOrchestratorService FirstJobs { get; } = Substitute.For<IAgentOrchestratorService>();

        public IAgentOrchestratorService CurrentJobs { get; } = Substitute.For<IAgentOrchestratorService>();

        public WorkItemProgress FirstJob { get; } = Job("first");

        public ITayOsUser First { get; } = TestUsers.Features(Guid.NewGuid());

        public ITayOsUser Current { get; } = TestUsers.Features(Guid.NewGuid());

        public IRenderedComponent<CascadingValue<ITayOsUser?>> Dashboard { get; private set; } = null!;

        public IRenderedComponent<DashboardShell> Shell { get; private set; } = null!;

        /// <summary>Renders the dashboard for <paramref name="user"/>, or switches the rendered dashboard to them.</summary>
        public void SignIn(ITayOsUser? user)
        {
            if (Dashboard is null)
            {
                Dashboard = _ui.Render<CascadingValue<ITayOsUser?>>(parameters => SetUser(parameters, user));
                Shell = Dashboard.FindComponent<DashboardShell>();
            }
            else
            {
                Dashboard.Render(parameters => SetUser(parameters, user));
            }
        }

        public Task OpenQueueAsync() => FollowAsync(_ui, Shell, "nav a[href='./queue']");

        public ValueTask DisposeAsync() => _ui.DisposeAsync();
    }

    [Fact]
    public async Task DashboardListsEveryPaneInOneNavigation()
    {
        // Arrange
        await using var ui = new BunitContext();
        RegisterManagementTestServices(ui);

        // Act
        var home = ui.Render<DashboardHome>();

        // Assert
        Assert.Single(home.FindAll("nav"));
        Assert.Equal(["Today", "Agents", "Queue", "Connections", "Pages", "Settings"],
            home.FindAll("#pane-list a").Select(link => link.TextContent.Trim()));
    }

    [Fact]
    public async Task TheManageAgentsLinkOpensAgentsOnTheDashboard()
    {
        // Arrange
        await using var ui = new BunitContext();
        RegisterManagementTestServices(ui);
        var home = ui.Render<DashboardHome>();

        // Act
        await FollowAsync(ui, home, "#pane-list [aria-label=Manage] a[href='./agents']");

        // Assert
        Assert.Equal("Dashboard", home.Find("h1").TextContent);
        Assert.Equal("Activity", home.Find("main [aria-label='Agents sections'] [aria-current=page]").TextContent);
    }

    [Fact]
    public async Task AnAgentsSectionKeepsAgentsSelectedInTheNavigation()
    {
        // Arrange
        await using var ui = new BunitContext();
        var navigation = RegisterManagementTestServices(ui);
        var home = ui.Render<DashboardHome>();
        await FollowAsync(ui, home, "#pane-list [aria-label=Manage] a[href='./agents']");

        // Act
        await home.Find("main [aria-label='Agents sections'] button:last-child").ClickAsync(new());

        // Assert
        Assert.EndsWith("/agents/schedules", navigation.Uri);
        Assert.Equal("Agents", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Equal("Schedules", home.Find("main [aria-label='Agents sections'] [aria-current=page]").TextContent);
    }

    [Theory]
    [InlineData("queue", "Queue", "workstreams")]
    [InlineData("connections", "Connections", ConnectionRoutes.PaneId)]
    [InlineData("pages", "Pages", PagesPaneView.PaneId)]
    [InlineData("today", "Today", "today")]
    public async Task DashboardNavigationSwitchesAcrossGroupsWithoutMovingDesktopFocus(string path, string label, string pane)
    {
        // Arrange
        await using var ui = new BunitContext();
        var navigation = RegisterManagementTestServices(ui);
        var home = ui.Render<DashboardHome>();
        await FollowAsync(ui, home, "#pane-list [aria-label=Manage] a[href='./agents']");
        await home.Find("main [aria-label='Agents sections'] button:last-child").ClickAsync(new());
        foreach (var earlier in new[] { "queue", "connections", "pages", "today" }.TakeWhile(earlier => earlier != path))
        {
            await FollowAsync(ui, home, $"#pane-list a[href='./{earlier}']");
        }

        // Act
        await FollowAsync(ui, home, $"#pane-list a[href='./{path}']");

        // Assert
        Assert.Equal(label, home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Equal(pane, home.FindComponent<OwnerPane>().Instance.Id);
        Assert.Empty(home.FindAll("main [aria-label='Agents sections']"));
        Assert.EndsWith($"/{path}", navigation.Uri);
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
        var home = RenderJobActions(ui, outcome);

        // Act
        await home.FindAll("main button").Single(button => button.TextContent == action).ClickAsync(new());

        // Assert
        Assert.Empty(home.FindAll("p[role=status]"));
        Assert.Equal(message, home.Find($".toast[data-severity='{severity}'] > span").TextContent);
        Assert.Equal(queueJob is not null, home.FindAll(".toast button").Any(button => button.TextContent == "View in Queue"));
        Assert.Equal(queueJob is null ? 1 : 2, home.FindAll(".toast button").Count);
    }

    [Theory]
    [InlineData("Retry", RetryJobId)]
    [InlineData("Cancel", OriginalJobId)]
    public async Task AJobActionToastOpensTheJobInQueue(string action, string queueJob)
    {
        // Arrange
        await using var ui = new BunitContext();
        var home = RenderJobActions(ui, "success");
        await home.FindAll("main button").Single(button => button.TextContent == action).ClickAsync(new());

        // Act
        await home.FindAll(".toast button").Single(button => button.TextContent == "View in Queue").ClickAsync(new());

        // Assert
        Assert.Equal("Dashboard", home.Find("h1").TextContent);
        Assert.Equal("Queue", home.Find("#pane-list [aria-current=true]").TextContent.Trim());
        Assert.Equal(queueJob, home.FindComponent<OwnerPane>().Instance.ItemId);
        Assert.EndsWith($"/queue/jobs/{queueJob}", ui.Services.GetRequiredService<NavigationManager>().Uri);
    }

    private static IRenderedComponent<MainLayout> RenderJobActions(BunitContext ui, string outcome)
    {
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
        return ui.Render<MainLayout>(p => p.Add(c => c.Body, builder =>
        {
            builder.OpenComponent<DashboardHome>(0);
            builder.CloseComponent();
        }));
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
        // Arrange
        await using var ui = new BunitContext();
        RegisterManagementTestServices(ui).NavigateTo(path);

        // Act
        var home = ui.Render<DashboardHome>();

        // Assert
        Assert.Equal("Dashboard", home.Find("h1").TextContent);
        Assert.Single(home.FindAll("#pane-list [aria-label=Manage] [aria-current=true]"));
        var activePane = home.FindComponent<OwnerPane>().Instance;
        Assert.Equal(pane, activePane.Id);
        Assert.Equal(accountsOutcome, activePane.Context.AccountsOutcome);
    }

    [Fact]
    public async Task TransientJobLookupFailureLeavesTheJobUnavailableForALaterRetry()
    {
        // Arrange
        await using var ui = new BunitContext();
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, Guid.NewGuid().ToString()));
        var orchestrator = Substitute.For<IAgentOrchestratorService>();
        orchestrator.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<WorkItemProgress>());
        orchestrator.GetByIdAsync(OriginalJobId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<WorkItemProgress?>(new Npgsql.NpgsqlException("Unavailable", new TimeoutException())));
        RegisterServices(ui, orchestrator, new FakeTimeProvider());
        var home = ui.Render<DashboardHome>();
        var read = home.FindComponent<OwnerPane>().Instance.Context.ReadJob!;

        // Act
        var job = await home.InvokeAsync(() => read(OriginalJobId, default));

        // Assert
        Assert.Null(job);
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
