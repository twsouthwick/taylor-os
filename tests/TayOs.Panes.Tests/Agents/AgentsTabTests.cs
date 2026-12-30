using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Agents;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Agents;

[Trait("Category", "Unit")]
public sealed partial class AgentsTabTests
{
    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, true)]
    [InlineData(true, true, true, true)]
    public async Task WithoutSettingsSectionsAgentsRequiresRunWorkOrSessions(bool runsAvailable, bool hasWork,
        bool hasSessions, bool visible)
    {
        var user = new PresenceUser();
        var visibility = new AgentsPaneView().Visibility.Requirement!;
        var failures = Substitute.For<IPaneFailures>();

        if (runsAvailable)
            user.Features.Set(Substitute.For<IUserAgents>());
        if (hasWork)
            user.Features.Set(OwnerAgentWork.Instance);
        if (hasSessions)
            user.Features.Set(OwnerCopilotSessions.Instance);
        Assert.Equal(visible, await visibility.ReadAsync(user, failures, NullLogger.Instance, default));
    }

    private sealed class PresenceUser : ITayOsUser
    {
        public Guid Id { get; } = Guid.NewGuid();
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task AgentsOpensOnAnEmptyActivityViewWithItsSectionsAndFilters()
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var ui = CreateEmptyActivityContext(owner);

        // Act
        var tab = Render(ui, owner);

        // Assert
        AssertView(tab, "Run history");
        Assert.Equal("Agents", tab.Shell().CommandTitle ?? tab.Shell().Title);
        Assert.Equal(["Activity", "My agents", "Schedules"],
            tab.FindAll("[aria-label='Agents sections'] button").Select(button => button.TextContent));
        Assert.Empty(tab.FindAll("[aria-label='Activity views']"));
        Assert.Equal(["Needs attention", "Runs in progress", "Live sessions"],
            tab.FindAll(".activity-tile__label").Select(label => label.TextContent));
        Assert.Equal(["All activity", "Runs", "Sessions"],
            tab.FindAll(".activity-filter button").Select(button => button.TextContent));
        Assert.Equal("true", Button(tab.Find(".activity-filter"), "All activity").GetAttribute("aria-pressed"));
        Assert.Equal(PaneRegion.Main, tab.RegionOf("no-activity"));
        Assert.Contains("No agent activity yet.", tab.Find("[data-state='no-activity']").TextContent);
        Assert.Empty(tab.FindAll("[data-state='activity-loading']"));
        Assert.Equal(["activity-detail"], tab.RegionControlIds(PaneRegion.Detail));
        Assert.NotNull(tab.Find("[data-state='no-selection']"));
    }

    [Fact]
    public async Task ChoosingAnActivityFilterSelectsItAndKeepsTheEmptyState()
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var ui = CreateEmptyActivityContext(owner);
        var tab = Render(ui, owner);

        // Act
        Button(tab.Find(".activity-filter"), "Sessions").Click();

        // Assert
        Assert.Equal("true", Button(tab.Find(".activity-filter"), "Sessions").GetAttribute("aria-pressed"));
        Assert.Contains("No agent activity yet.", tab.Find("[data-state='no-activity']").TextContent);
    }

    [Theory]
    [InlineData("My agents")]
    [InlineData("Schedules")]
    public async Task OtherAgentsSectionsShowOnlyTheirOwnViewWithoutTheActivityDetail(string view)
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var ui = CreateEmptyActivityContext(owner);
        var tab = Render(ui, owner);

        // Act
        Show(tab, view);

        // Assert
        AssertView(tab, view);
        Assert.Empty(tab.FindAll("[aria-label='My agents views']"));
        Assert.Empty(tab.RegionControlIds(PaneRegion.Detail));
        Assert.Empty(tab.FindAll(".activity-summary"));
        Assert.Equal(view, Assert.Single(tab.FindAll("section.agent-runs-view")).QuerySelector("h3")!.TextContent);
    }

    [Fact]
    public async Task ReturningToActivityKeepsTheChosenFilterAndTheDetail()
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var ui = CreateEmptyActivityContext(owner);
        var tab = Render(ui, owner);
        Button(tab.Find(".activity-filter"), "Sessions").Click();
        Show(tab, "Schedules");

        // Act
        Show(tab, "Run history");

        // Assert
        AssertView(tab, "Run history");
        Assert.Equal("true", Button(tab.Find(".activity-filter"), "Sessions").GetAttribute("aria-pressed"));
        Assert.Equal(["activity-detail"], tab.RegionControlIds(PaneRegion.Detail));
    }

    private static BunitContext CreateEmptyActivityContext(Guid owner)
    {
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var ui = CreateContext(history, owner, out _);
        var sessions = Substitute.For<ICopilotSessionsPaneSource>();
        sessions.ListAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<CopilotSessionSummary>());
        ui.Services.AddSingleton(sessions);
        return ui;
    }

    [Fact]
    public async Task ActivityRowsShowARunsTriggerRevisionAndWhetherItNeedsAttention()
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var ui = CreateFailedRunContext(owner, out _);

        // Act
        var tab = Render(ui, owner);

        // Assert
        var row = tab.Find("[data-run-id]");
        Assert.Contains("Scheduled", row.TextContent);
        Assert.Contains("v2", row.TextContent);
        AssertView(tab, "Run history");
        Assert.Equal("1", tab.Find("[data-tile=NeedsAttention] .activity-tile__count").TextContent);
    }

    [Fact]
    public async Task ShowsFailureSeparatelyFromLastSuccessAndOnlyLinksSafeAttribution()
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var ui = CreateFailedRunContext(owner, out _);
        var tab = Render(ui, owner);

        // Act
        tab.Find("[data-run-id]").Click();

        // Assert
        Assert.Equal("true", tab.Find("[data-run-id]").GetAttribute("aria-current"));
        Assert.Equal(1, tab.Shell().DetailRequest);
        Assert.Equal("Back to activity", tab.Shell().BackLabel);
        var detail = tab.Find("#agent-run-detail");
        Assert.Contains("Check the source permissions.", detail.TextContent);
        Assert.Contains("Revision v1", detail.QuerySelector("section[aria-label='Last successful result']")!.TextContent);
        Assert.Contains("<script>result</script>", detail.QuerySelector(".run-output")!.TextContent);
        Assert.Empty(detail.QuerySelectorAll("img, script"));
        var link = Assert.Single(detail.QuerySelectorAll("a"));
        Assert.Equal("https://example.test/article", link.GetAttribute("href"));
        Assert.Equal("noopener noreferrer", link.GetAttribute("rel"));
        Assert.Contains("<img src=bad>", detail.TextContent);
        Assert.Equal(4, detail.QuerySelectorAll("dl time").Length);
    }

    [Fact]
    public async Task ShowingOlderRunsWhenNoneRemainKeepsTheListAndHidesTheButton()
    {
        // Arrange
        var owner = Guid.NewGuid();
        await using var ui = CreateFailedRunContext(owner, out var latest);
        var tab = Render(ui, owner);

        // Act
        tab.Find(".activity-list__older").Click();

        // Assert
        Assert.Equal(latest.Id.ToString(), Assert.Single(tab.FindAll("[data-run-id]")).GetAttribute("data-run-id"));
        Assert.Empty(tab.FindAll(".activity-list__older"));
    }

    private static BunitContext CreateFailedRunContext(Guid owner, out AgentRunSummary latest)
    {
        latest = Run(WorkItemStatus.Failed) with { Message = "Check the source permissions." };
        var sources = new[]
        {
            new SourceAttribution("Example", "https://example.test/article"),
            new SourceAttribution("<img src=bad>", "javascript:alert(1)"),
            new SourceAttribution("Credential-bearing link", "https://user:secret@example.test/"),
            new SourceAttribution("Relative link", "/account/delete")
        };
        var source = Substitute.For<IAgentRunHistory>();
        source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([latest], 50));
        source.ListAsync(50, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        source.ReadAsync(latest.Id, Arg.Any<CancellationToken>()).Returns(
            new AgentRunDetail(latest, null, new("v1", Now.AddDays(-1), "<script>result</script> [unsafe](javascript:alert(1))", sources)));
        return CreateContext(source, owner, out _);
    }

    [Fact]
    public async Task ShowsOptedInResultsAsCardsAndFallsBackToTheTextWithANotice()
    {
        var latest = Run(WorkItemStatus.Completed);
        var card = Card.Create().Text("**Summary**", heading: true).Facts(new Fact("Unread", "3")).Build(fallbackText: "Unread: 3");
        var sources = new[] { new SourceAttribution("Example", "https://example.test/article") };
        var source = Substitute.For<IAgentRunHistory>();
        source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([latest], null));
        source.ReadAsync(latest.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(latest,
            new("v2", Now, "Unread: 3", sources) { Card = card, SourceStatuses = ["Mail: read"] },
            new("v1", Now.AddDays(-1), "Plain fallback.", []) { CardUnavailable = true }));
        var owner = Guid.NewGuid();
        await using var ui = CreateContext(source, owner, out _);
        var tab = Render(ui, owner);

        tab.Find("[data-run-id]").Click();
        var current = tab.Find("section[aria-label='Current result']");
        var output = current.QuerySelector(".copilot-output .adaptive-card")!;
        Assert.Equal("Summary", output.QuerySelector("h3 strong")!.TextContent);
        Assert.Contains("Unread", output.TextContent);
        Assert.Null(current.QuerySelector(".run-output"));
        Assert.Null(current.QuerySelector("[data-state='run-card-unavailable']"));
        Assert.Contains("Mail: read", current.TextContent);
        Assert.Equal("https://example.test/article", Assert.Single(current.QuerySelectorAll("a")).GetAttribute("href"));

        var previous = tab.Find("section[aria-label='Last successful result']");
        Assert.Null(previous.QuerySelector(".copilot-output"));
        Assert.NotNull(previous.QuerySelector("[data-state='run-card-unavailable']"));
        Assert.Equal("Plain fallback.", previous.QuerySelector(".run-output")!.TextContent);
    }

    [Fact]
    public async Task AnotherOwnersChangeDoesNotRefreshTheSelectedRun()
    {
        // Arrange
        await using var fixture = new SelectedRunFixture();
        fixture.Current = fixture.Current with { Status = WorkItemStatus.Running, StartedAt = Now };

        // Act
        fixture.Changes.Publish(Guid.NewGuid(), ChangeTopic.Jobs);

        // Assert
        Assert.Equal("Queued", fixture.Status());
    }

    [Fact]
    public async Task AnOwnersJobChangeRefreshesTheSelectedRun()
    {
        // Arrange
        await using var fixture = new SelectedRunFixture();
        fixture.Current = fixture.Current with { Status = WorkItemStatus.Running, StartedAt = Now };

        // Act
        fixture.Changes.Publish(fixture.Owner, ChangeTopic.Jobs);

        // Assert
        fixture.Tab.WaitForAssertion(() => Assert.Equal("Running", fixture.Status()));
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheLastLoadedRun()
    {
        // Arrange
        await using var fixture = await SelectedRunFixture.RunningAsync();
        fixture.FailRefresh = true;

        // Act
        fixture.Changes.Publish(fixture.Owner, ChangeTopic.Jobs);

        // Assert
        fixture.Tab.WaitForAssertion(() => Assert.NotNull(fixture.Tab.Find("[data-state='run-load-failed']")));
        Assert.Equal("Running", fixture.Status());
    }

    [Fact]
    public async Task RetryingAFailedRefreshClearsItsError()
    {
        // Arrange
        await using var fixture = await SelectedRunFixture.RunningAsync();
        fixture.FailRefresh = true;
        fixture.Changes.Publish(fixture.Owner, ChangeTopic.Jobs);
        fixture.Tab.WaitForAssertion(() => Assert.NotNull(fixture.Tab.Find("[data-state='run-load-failed']")));
        fixture.FailRefresh = false;

        // Act
        fixture.Tab.Find("[data-state='run-load-failed'] button").Click();

        // Assert
        Assert.Empty(fixture.Tab.FindAll("[data-state='run-load-failed']"));
    }

    [Fact]
    public async Task CancellingARunAsksForConfirmationFirst()
    {
        // Arrange
        await using var fixture = new SelectedRunFixture();

        // Act
        fixture.Tab.Find(".action-confirmation button").Click();

        // Assert
        await fixture.Source.DidNotReceive().CancelAsync(fixture.Id, Arg.Any<CancellationToken>());
        Assert.NotNull(fixture.Tab.Find(".action-confirmation__actions button"));
    }

    [Fact]
    public async Task ConfirmingCancellationRequestsItAndShowsTheRunCancelling()
    {
        // Arrange
        await using var fixture = new SelectedRunFixture();
        fixture.Tab.Find(".action-confirmation button").Click();

        // Act
        fixture.Tab.Find(".action-confirmation__actions button").Click();

        // Assert
        await fixture.Source.Received(1).CancelAsync(fixture.Id, Arg.Any<CancellationToken>());
        Assert.Equal("Cancelling", fixture.Status());
        Assert.Empty(fixture.Tab.FindAll(".action-confirmation button"));
    }

    [Fact]
    public async Task ACancelledRunUpdatesItsDetailAndRowAndStaysSelected()
    {
        // Arrange
        await using var fixture = new SelectedRunFixture();
        fixture.Tab.Find(".action-confirmation button").Click();
        fixture.Tab.Find(".action-confirmation__actions button").Click();
        fixture.Current = fixture.Current with { Status = WorkItemStatus.Cancelled, CompletedAt = Now, Message = "Cancelled." };

        // Act
        fixture.Changes.Publish(fixture.Owner, ChangeTopic.Jobs);

        // Assert
        fixture.Tab.WaitForAssertion(() => Assert.Equal("Cancelled", fixture.Status()));
        Assert.Equal("Cancelled", fixture.Tab.Find(".activity-list .status-chip").TextContent);
        Assert.Equal("true", fixture.Tab.Find("[data-run-id]").GetAttribute("aria-current"));
    }

    private sealed class SelectedRunFixture : IAsyncDisposable
    {
        private readonly BunitContext _ui;

        public SelectedRunFixture()
        {
            Current = Run(WorkItemStatus.Queued) with { StartedAt = null, CompletedAt = null };
            Id = Current.Id;
            Source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(_ => new AgentRunPage([Current], null));
            Source.ReadAsync(Id, Arg.Any<CancellationToken>()).Returns(_ => FailRefresh
                ? Task.FromException<AgentRunDetail?>(new TimeoutException())
                : Task.FromResult<AgentRunDetail?>(new AgentRunDetail(Current, null, null)));
            Source.CancelAsync(Id, Arg.Any<CancellationToken>()).Returns(_ =>
            {
                Current = Current with { CancelRequested = true, Message = "Cancellation requested." };
                return true;
            });
            _ui = CreateContext(Source, Owner, out var changes);
            Changes = changes;
            _ui.Services.GetRequiredService<IPaneFailures>().IsTransient(Arg.Any<TimeoutException>()).Returns(true);
            Tab = Render(_ui, Owner);
            Tab.Find("[data-run-id]").Click();
        }

        public Guid Owner { get; } = Guid.NewGuid();
        public Guid Id { get; }
        public AgentRunSummary Current { get; set; }
        public bool FailRefresh { get; set; }
        public IAgentRunHistory Source { get; } = Substitute.For<IAgentRunHistory>();
        public FakeOwnerChanges Changes { get; }
        public IRenderedComponent<AgentsTab> Tab { get; }

        public static Task<SelectedRunFixture> RunningAsync()
        {
            var fixture = new SelectedRunFixture();
            fixture.Current = fixture.Current with { Status = WorkItemStatus.Running, StartedAt = Now };
            fixture.Changes.Publish(fixture.Owner, ChangeTopic.Jobs);
            fixture.Tab.WaitForAssertion(() => Assert.Equal("Running", fixture.Status()));
            return Task.FromResult(fixture);
        }

        public string Status() => Tab.Find("#agent-run-detail .status-chip").TextContent;

        public ValueTask DisposeAsync() => _ui.DisposeAsync();
    }

    [Fact]
    public async Task DistinguishesFailedLoadsFromAnExpiredRunAndCanRetryBoth()
    {
        var owner = Guid.NewGuid();
        var current = Run(WorkItemStatus.Completed);
        var list = new TaskCompletionSource<AgentRunPage>();
        var detail = new TaskCompletionSource<AgentRunDetail?>();
        var source = Substitute.For<IAgentRunHistory>();
        source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(list.Task, Task.FromResult(new AgentRunPage([current], null)));
        source.ReadAsync(current.Id, Arg.Any<CancellationToken>()).Returns(detail.Task, Task.FromResult<AgentRunDetail?>(null));
        await using var ui = CreateContext(source, owner, out _);
        ui.Services.GetRequiredService<IPaneFailures>().IsTransient(Arg.Any<TimeoutException>()).Returns(true);
        var tab = Render(ui, owner);

        Assert.NotNull(tab.Find("[data-state='activity-loading']"));
        list.SetException(new TimeoutException());
        tab.WaitForAssertion(() => tab.Find("[data-state='runs-load-failed'] button").Click());
        tab.Find("[data-run-id]").Click();
        tab.WaitForElement("[data-state='run-loading']");
        detail.SetException(new TimeoutException());
        tab.WaitForAssertion(() => tab.Find("[data-state='run-load-failed'] button").Click());
        tab.WaitForElement("[data-state='run-unavailable']");
        Assert.Equal("true", tab.Find("[data-run-id]").GetAttribute("aria-current"));
    }

    [Fact]
    public async Task BuiltInLaunchRequiresAnExplicitSourceAndConsentAndFollowsTheNewRun()
    {
        var owner = Guid.NewGuid();
        var current = Run(WorkItemStatus.Queued);
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([current], null));
        history.ReadAsync(current.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(current, null, null));
        var catalog = Substitute.For<IBuiltInAgents>();
        catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BuiltInAgentsPage(
            [new("test.brief", "1", "Daily Briefing", "Summarize sources.",
                [new("test.mail", "Mail", "Read mail.", false, [], "Connect and sync a mailbox in Mail."),
                    new("test.feed", "News", "Read news.", true, [new("feed-1", "Selected feed")])], 1)], null));
        catalog.StartAsync("test.brief", "1", Arg.Is<IReadOnlyDictionary<string, string>>(
                items => items.Count == 1 && items["test.feed"] == "feed-1"), true, Arg.Any<CancellationToken>())
            .Returns(new BuiltInAgentStart(current.Id, null));
        await using var ui = CreateContext(history, owner, out _, catalog);
        var tab = Render(ui, owner);

        Show(tab, "My agents");
        SelectBuiltIn(tab);
        Assert.Contains("Connect and sync a mailbox", tab.Markup);
        Assert.Contains("News (required)", tab.Markup);
        Assert.Contains("Choose at least one source. Unselected", tab.Markup);
        Assert.True(RunButton().HasAttribute("disabled"));
        tab.Find("input[type=checkbox]").Change(true);
        Assert.True(RunButton().HasAttribute("disabled"));
        tab.Find(".built-in-source:last-child select").Change("feed-1");
        Assert.True(RunButton().HasAttribute("disabled"));
        tab.Find("input[type=checkbox]").Change(true);
        Assert.False(RunButton().HasAttribute("disabled"));
        RunButton().Click();
        AssertView(tab, "Run history");
        Assert.Equal("true", tab.Find("[data-run-id]").GetAttribute("aria-current"));
        tab.WaitForAssertion(() => Assert.Contains("Agent run queued.", tab.Markup));
        await history.Received(1).ReadAsync(current.Id, Arg.Any<CancellationToken>());

        AngleSharp.Dom.IElement RunButton() => tab.FindAll("section[aria-label='Built-in agent details'] button")
            .Single(button => button.TextContent.Trim() == "Run agent");
    }

    [Fact]
    public async Task BuiltInLaunchShowsAndEnforcesTheDefinitionsMinimumSourceCount()
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var catalog = Substitute.For<IBuiltInAgents>();
        catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BuiltInAgentsPage(
            [new("test.digest", "1", "Digest", "Summarize sources.",
                [new("test.mail", "Mail", "Read mail.", false, [new("inbox", "Inbox")]),
                    new("test.feed", "News", "Read news.", false, [new("feed-1", "Selected feed")])], 2)], null));
        await using var ui = CreateContext(history, owner, out _, catalog);
        var tab = Render(ui, owner);

        Show(tab, "My agents");
        SelectBuiltIn(tab);
        Assert.Contains("Choose at least 2 sources. Unselected", tab.Markup);
        tab.Find(".built-in-source:last-child select").Change("feed-1");
        tab.Find("input[type=checkbox]").Change(true);
        Assert.True(RunButton().HasAttribute("disabled"));
        tab.FindAll(".built-in-source select")[0].Change("inbox");
        tab.Find("input[type=checkbox]").Change(true);
        Assert.False(RunButton().HasAttribute("disabled"));

        AngleSharp.Dom.IElement RunButton() => tab.FindAll("section[aria-label='Built-in agent details'] button")
            .Single(button => button.TextContent.Trim() == "Run agent");
    }

    [Fact]
    public async Task ReturningToRunHistoryKeepsTheSelectedRunWithoutReloadingIt()
    {
        // Arrange
        await using var fixture = new SectionChoicesFixture();

        // Act
        Show(fixture.Tab, "Run history");

        // Assert
        Assert.Equal("true", fixture.Tab.Find("[data-run-id]").GetAttribute("aria-current"));
        Assert.Contains("briefing", fixture.Tab.Find("#agent-run-detail header").TextContent);
        await fixture.History.Received(1).ReadAsync(fixture.Current.Id, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturningToMyAgentsKeepsTheBuiltInChoicesWithoutReloadingThem()
    {
        // Arrange
        await using var fixture = new SectionChoicesFixture();
        Show(fixture.Tab, "Run history");

        // Act
        Show(fixture.Tab, "My agents");

        // Assert
        var tab = fixture.Tab;
        Assert.Equal("true", tab.Find("[aria-label='Agent definitions'] button").GetAttribute("aria-current"));
        Assert.Equal("feed-1", tab.Find(".built-in-source select").GetAttribute("value"));
        Assert.True(tab.Find("section[aria-label='Built-in agent details'] input[type=checkbox]").HasAttribute("checked"));
        await fixture.Catalog.Received(1).LoadAsync(Arg.Any<CancellationToken>());
    }

    private sealed class SectionChoicesFixture : IAsyncDisposable
    {
        private readonly BunitContext _ui;

        public SectionChoicesFixture()
        {
            var owner = Guid.NewGuid();
            History.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([Current], null));
            History.ReadAsync(Current.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(Current, null, null));
            Catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BuiltInAgentsPage(
                [new("test.brief", "1", "Daily Briefing", "Summarize sources.",
                    [new("test.feed", "News", "Read news.", true, [new("feed-1", "Selected feed")])], 1)], null));
            _ui = CreateContext(History, owner, out _, Catalog);
            Tab = Render(_ui, owner);
            Tab.Find("[data-run-id]").Click();
            Show(Tab, "My agents");
            SelectBuiltIn(Tab);
            Tab.Find(".built-in-source select").Change("feed-1");
            Tab.Find("section[aria-label='Built-in agent details'] input[type=checkbox]").Change(true);
        }

        public AgentRunSummary Current { get; } = Run(WorkItemStatus.Completed);
        public IAgentRunHistory History { get; } = Substitute.For<IAgentRunHistory>();
        public IBuiltInAgents Catalog { get; } = Substitute.For<IBuiltInAgents>();
        public IRenderedComponent<AgentsTab> Tab { get; }

        public ValueTask DisposeAsync() => _ui.DisposeAsync();
    }

    [Fact]
    public async Task CatalogReloadPreservesUnchangedRunInputsAndRemovalConfirmationButInvalidatesRevokedSources()
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var catalog = Substitute.For<IBuiltInAgents>();
        var disabled = false;
        catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new BuiltInAgentsPage(
            [new("fixture.brief", "1", "Fixture briefing", "Summarize fixture sources.",
                [new("fixture.feed", "News", "Read news.", true, [new("feed-1", "Fixture feed") { Disabled = disabled }])], 1)], null));
        await using var ui = CreateContext(history, owner, out var changes, catalog);
        var tab = Render(ui, owner);

        Show(tab, "My agents");
        SelectBuiltIn(tab);
        Source().Change("feed-1");
        Approval().Change(true);
        Button(Details(), "Remove").Click();
        Button(tab.Find("section[aria-label='My agents']"), "Refresh my agents and sources").Click();

        Assert.Equal("feed-1", Source().GetAttribute("value"));
        Assert.True(Approval().HasAttribute("checked"));
        Assert.False(Button(Details(), "Run agent").HasAttribute("disabled"));
        Assert.NotNull(Button(Details(), "Confirm removal"));

        disabled = true;
        changes.Publish(owner, ChangeTopic.AgentDefinitions);
        tab.WaitForAssertion(() => Assert.True(Source().HasAttribute("disabled")));
        Assert.Equal("", Source().GetAttribute("value"));
        Assert.False(Approval().HasAttribute("checked"));
        Assert.True(Button(Details(), "Run agent").HasAttribute("disabled"));
        Assert.NotNull(Button(Details(), "Confirm removal"));

        AngleSharp.Dom.IElement Details() => tab.Find("section[aria-label='Built-in agent details']");
        AngleSharp.Dom.IElement Source() => Details().QuerySelector(".built-in-source select")!;
        AngleSharp.Dom.IElement Approval() => Details().QuerySelector("input[type=checkbox]")!;
    }

    [Fact]
    public async Task DraftEditsSentBeforeTheNextRenderAllApply()
    {
        await using var ui = new BunitContext();
        ui.Services.AddSingleton<IOwnerChanges>(new FakeOwnerChanges(Guid.NewGuid()));
        ui.AddCurrentUser();
        List<Func<PrivateAgentDraft, PrivateAgentDraft>> agentChanges = [];
        var agent = ui.Render<PrivateAgents>(parameters => parameters
            .Add(c => c.Context, new([], null, default, default))
            .Add(c => c.Model, new PrivateAgentsData(new([], [], null), new(null, null, "Old name", "Old instructions", []), null,
                false, false, false, null) { OnDraftChanged = EventCallback.Factory.Create<Func<PrivateAgentDraft, PrivateAgentDraft>>(this, agentChanges.Add) }));
        var title = agent.Find("input[maxlength='160']");
        var instructions = agent.Find("textarea");
        var cardOutput = agent.FindAll("label.agent-choice").Single(label => label.TextContent.Contains("Show the result as a card"))
            .QuerySelector("input")!;
        title.Change("New name");
        instructions.Change("New instructions");
        cardOutput.Change(true);
        var draft = agentChanges.Aggregate(new PrivateAgentDraft(null, null, "Old name", "Old instructions", []), (current, change) => change(current));
        Assert.Equal(("New name", "New instructions", true), (draft.Title, draft.Instructions, draft.CardOutput));

        List<Func<AgentScheduleDraft, AgentScheduleDraft>> scheduleChanges = [];
        var original = new AgentScheduleDraft(null, null, "agent", "0 7 * * *", "UTC", new Dictionary<string, string>());
        var schedule = ui.Render<AgentSchedules>(parameters => parameters
            .Add(c => c.Context, new([], null, default, default))
            .Add(c => c.Model, new AgentSchedulesData(new([], [new("agent", "Agent", [])], ["UTC"], null), original, null, null, null,
                false, false, null) { OnDraftChanged = EventCallback.Factory.Create<Func<AgentScheduleDraft, AgentScheduleDraft>>(this, scheduleChanges.Add) }));
        var cron = schedule.Find("input[maxlength='120']");
        var zone = schedule.Find("input[maxlength='64']");
        cron.Change("0 9 * * 1-5");
        zone.Change("America/Los_Angeles");
        var scheduled = scheduleChanges.Aggregate(original, (current, change) => change(current));
        Assert.Equal(("0 9 * * 1-5", "America/Los_Angeles"), (scheduled.Cron, scheduled.TimeZone));
    }

    [Fact]
    public async Task ScheduledMailPickerDisablesAccountsThatLackReadAccess()
    {
        await using var ui = new BunitContext();
        ui.Services.AddSingleton<IOwnerChanges>(new FakeOwnerChanges(Guid.NewGuid()));
        ui.AddCurrentUser();
        var source = new BuiltInSourceChoice("mail", "Mail", "Mail source", true,
            [new("calendar-only", "Personal (no read mail access)") { Disabled = true }], "Add read mail access in Accounts.");
        var draft = new AgentScheduleDraft(null, null, "agent", "0 7 * * *", "UTC", new Dictionary<string, string>());
        var schedule = ui.Render<AgentSchedules>(parameters => parameters
            .Add(c => c.Context, new([], null, default, default))
            .Add(c => c.Model, new AgentSchedulesData(new([], [new("agent", "Agent", [source])], ["UTC"], null),
                draft, null, null, null, false, false, null)));

        Assert.True(schedule.Find("option[value='calendar-only']").HasAttribute("disabled"));
        Assert.Contains("Add read mail access in Accounts.", schedule.Find(".schedule-source").TextContent);
    }

    [Fact]
    public async Task ARunLinkOutsideTheVisiblePageLoadsItsDetail()
    {
        // Arrange
        var link = new RunLinkFixture();
        await using var ui = link.Context;

        // Act
        var tab = link.Render();

        // Assert
        Assert.NotNull(tab.Find("[data-state='run-loading']"));
        Assert.True(tab.Shell().DetailRequest > 0);
    }

    [Fact]
    public async Task LeavingARunLinkCancelsItsReadAndClearsTheDetail()
    {
        // Arrange
        var link = new RunLinkFixture();
        await using var ui = link.Context;
        var tab = link.Render();

        // Act
        link.Go(tab, new PaneDestination(AgentsPaneView.PaneId));

        // Assert
        Assert.True(link.FirstRead.IsCancellationRequested);
        Assert.Equal(0, tab.Shell().DetailRequest);
        Assert.NotNull(tab.Find("[data-state='no-selection']"));
    }

    [Fact]
    public async Task AReadThatFinishesAfterLeavingTheRunLinkIsIgnored()
    {
        // Arrange
        var link = new RunLinkFixture();
        await using var ui = link.Context;
        var tab = link.Render();
        link.Go(tab, new PaneDestination(AgentsPaneView.PaneId));

        // Act
        link.Late.SetResult(new AgentRunDetail(link.Older with { Definition = "stale" }, null, null));

        // Assert
        Assert.DoesNotContain("stale", tab.Markup);
    }

    [Fact]
    public async Task ReturningToARunLinkShowsTheRunWithoutAddingItToTheList()
    {
        // Arrange
        var link = new RunLinkFixture();
        await using var ui = link.Context;
        var tab = link.Render();
        link.Go(tab, new PaneDestination(AgentsPaneView.PaneId));
        link.Late.SetResult(new AgentRunDetail(link.Older with { Definition = "stale" }, null, null));

        // Act
        link.Go(tab, AgentsPaneView.Run(link.Older.Id));

        // Assert
        Assert.Equal("older-run", tab.Find("#agent-run-detail h3").TextContent);
        Assert.DoesNotContain(link.Older.Id.ToString(), tab.Find(".activity-list").InnerHtml);
    }

    [Fact]
    public async Task ChoosingAListedRunFromARunLinkNavigatesWithoutRunActions()
    {
        // Arrange
        var link = new RunLinkFixture();
        await using var ui = link.Context;
        var tab = link.Render();
        link.Go(tab, new PaneDestination(AgentsPaneView.PaneId));
        link.Late.SetResult(new AgentRunDetail(link.Older with { Definition = "stale" }, null, null));
        link.Go(tab, AgentsPaneView.Run(link.Older.Id));

        // Act
        tab.Find("[data-run-id]").Click();

        // Assert
        Assert.Equal(AgentsPaneView.Run(link.Listed.Id), Assert.Single(link.Navigated));
        Assert.Equal("older-run", tab.Find("#agent-run-detail h3").TextContent);
        await link.Source.DidNotReceive().CancelAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await link.Source.Received(1).ListAsync(null, Arg.Any<CancellationToken>());
    }

    private sealed class RunLinkFixture
    {
        public RunLinkFixture()
        {
            Source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([Listed], 50));
            Source.ReadAsync(Listed.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(Listed, null, null));
            Source.ReadAsync(Older.Id, Arg.Any<CancellationToken>()).Returns(
                call => { FirstRead = call.Arg<CancellationToken>(); return Late.Task; },
                _ => Task.FromResult<AgentRunDetail?>(new AgentRunDetail(Older, null, null)));
            Context = CreateContext(Source, Owner, out _);
        }

        public Guid Owner { get; } = Guid.NewGuid();
        public AgentRunSummary Listed { get; } = Run(WorkItemStatus.Completed);
        public AgentRunSummary Older { get; } = Run(WorkItemStatus.Running) with { Definition = "older-run" };
        public IAgentRunHistory Source { get; } = Substitute.For<IAgentRunHistory>();
        public CancellationToken FirstRead { get; private set; }
        public TaskCompletionSource<AgentRunDetail?> Late { get; } = new();
        public List<PaneDestination> Navigated { get; } = [];
        public BunitContext Context { get; }

        public IRenderedComponent<CascadingValue<PaneNavigation>> Render() =>
            RenderAt(Context, Owner, AgentsPaneView.Run(Older.Id), Navigated);

        public void Go(IRenderedComponent<CascadingValue<PaneNavigation>> tab, PaneDestination destination) =>
            tab.Render(p => At(p, Context, Owner, destination, Navigated));
    }

    [Fact]
    public async Task ReturningToRunHistoryFromALinkedRunShowsTheList()
    {
        // Arrange
        var link = new LinkedRunFixture();
        await using var ui = link.Context;
        var tab = link.RenderInMyAgents();
        Show(tab.FindComponent<AgentsTab>(), "Run history");

        // Act
        link.Go(tab, link.Navigated[1]);

        // Assert
        Assert.Equal(0, tab.Shell().DetailRequest);
        Assert.Empty(tab.FindAll("#agent-run-detail h3"));
    }

    [Fact]
    public async Task ChoosingTheLinkedRunAfterSwitchingSectionsReopensItsDetail()
    {
        // Arrange
        var link = new LinkedRunFixture();
        await using var ui = link.Context;
        var tab = link.RenderInMyAgents();
        Show(tab.FindComponent<AgentsTab>(), "Run history");
        link.Go(tab, link.Navigated[1]);
        tab.Find("[data-run-id]").Click();

        // Act
        link.Go(tab, link.Navigated[2]);

        // Assert
        Assert.Equal(AgentsPaneView.Run(link.Current.Id), link.Navigated[2]);
        Assert.True(tab.Shell().DetailRequest > 0);
        await link.Source.Received(2).ReadAsync(link.Current.Id, Arg.Any<CancellationToken>());
    }

    private sealed class LinkedRunFixture
    {
        public LinkedRunFixture()
        {
            Source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([Current], null));
            Source.ReadAsync(Current.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(Current, null, null));
            Context = CreateContext(Source, Owner, out _);
        }

        public Guid Owner { get; } = Guid.NewGuid();
        public AgentRunSummary Current { get; } = Run(WorkItemStatus.Completed);
        public IAgentRunHistory Source { get; } = Substitute.For<IAgentRunHistory>();
        public List<PaneDestination> Navigated { get; } = [];
        public BunitContext Context { get; }

        public IRenderedComponent<CascadingValue<PaneNavigation>> RenderInMyAgents()
        {
            var tab = RenderAt(Context, Owner, AgentsPaneView.Run(Current.Id), Navigated);
            Show(tab.FindComponent<AgentsTab>(), "My agents");
            Go(tab, Assert.Single(Navigated));
            return tab;
        }

        public void Go(IRenderedComponent<CascadingValue<PaneNavigation>> tab, PaneDestination destination) =>
            tab.Render(p => At(p, Context, Owner, destination, Navigated));
    }

    [Fact]
    public async Task UnknownAndInaccessibleRunsShowTheSameUnavailableStateInTheDetail()
    {
        // Arrange
        await using var ui = CreateUnknownRunContext(out var owner);

        // Act
        var tab = RenderAt(ui, owner, AgentsPaneView.Run(Guid.NewGuid()), []);

        // Assert
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("run-detail"));
        Assert.Contains("This run is no longer available.", tab.Find("[data-state='run-unavailable']").TextContent);
    }

    [Fact]
    public async Task AnUnavailableRunOffersAWayBackToActivity()
    {
        // Arrange
        await using var ui = CreateUnknownRunContext(out var owner);
        var navigated = new List<PaneDestination>();
        var tab = RenderAt(ui, owner, AgentsPaneView.Run(Guid.NewGuid()), navigated);

        // Act
        Button(tab.Find("[data-state='run-unavailable']"), "Back to activity").Click();

        // Assert
        Assert.Equal(new PaneDestination(AgentsPaneView.PaneId, "activity"), Assert.Single(navigated));
    }

    private static BunitContext CreateUnknownRunContext(out Guid owner)
    {
        owner = Guid.NewGuid();
        var source = Substitute.For<IAgentRunHistory>();
        source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        source.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((AgentRunDetail?)null);
        return CreateContext(source, owner, out _);
    }

    [Fact]
    public async Task ActivityMixesRunsAndSessionsNewestFirstWithTypeFiltersAndTiles()
    {
        var owner = Guid.NewGuid();
        var done = Run(WorkItemStatus.Completed) with { Definition = "done-run" };
        var failed = Run(WorkItemStatus.Failed) with { Definition = "failed-run", CreatedAt = Now.AddMinutes(-20) };
        var running = Run(WorkItemStatus.Running) with { Definition = "running-run", CreatedAt = Now.AddMinutes(-1), CompletedAt = null };
        var live = Session("live-session", CopilotSessionState.Running, Now.AddMinutes(-3));
        var broken = Session("broken-session", CopilotSessionState.Failed, Now.AddMinutes(-10), Now.AddMinutes(-9));
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([running, done, failed], null));
        await using var ui = CreateContext(history, owner, out _);
        ui.Services.AddSingleton(Sessions(live, broken));
        var tab = Render(ui, owner);

        Assert.Equal(["Run running-run", "Session live-session", "Run done-run", "Session broken-session", "Run failed-run"], Rows(tab));
        Assert.Equal([("NeedsAttention", "2"), ("RunsInProgress", "1"), ("LiveSessions", "1")],
            tab.FindAll(".activity-tile").Select(tile => (tile.GetAttribute("data-tile")!, tile.QuerySelector(".activity-tile__count")!.TextContent)));

        Button(tab.Find(".activity-filter"), "Runs").Click();
        Assert.Equal(["Run running-run", "Run done-run", "Run failed-run"], Rows(tab));
        Button(tab.Find(".activity-filter"), "Sessions").Click();
        Assert.Equal(["Session live-session", "Session broken-session"], Rows(tab));
        Assert.Equal("false", Button(tab.Find(".activity-filter"), "Runs").GetAttribute("aria-pressed"));

        tab.Find("[data-tile=NeedsAttention]").Click();
        Assert.Equal("true", tab.Find("[data-tile=NeedsAttention]").GetAttribute("aria-pressed"));
        Assert.Equal("true", Button(tab.Find(".activity-filter"), "All activity").GetAttribute("aria-pressed"));
        Assert.Equal(["Session broken-session", "Run failed-run"], Rows(tab));
        tab.Find("[data-tile=NeedsAttention]").Click();
        Assert.Equal(5, Rows(tab).Length);

        tab.Find("[data-tile=RunsInProgress]").Click();
        Assert.Equal("true", Button(tab.Find(".activity-filter"), "Runs").GetAttribute("aria-pressed"));
        Assert.Equal(["Run running-run"], Rows(tab));
        Button(tab.Find(".activity-filter"), "Sessions").Click();
        Assert.Equal("false", tab.Find("[data-tile=RunsInProgress]").GetAttribute("aria-pressed"));
        Assert.Equal(2, Rows(tab).Length);

        tab.Find("[data-tile=LiveSessions]").Click();
        Assert.Equal(["Session live-session"], Rows(tab));
        Assert.Equal("Clear filter: Live sessions", tab.Find(".activity-summary__clear").GetAttribute("aria-label"));
        tab.Find(".activity-summary__clear").Click();
        Assert.Equal(5, Rows(tab).Length);
        Assert.Empty(tab.FindAll(".activity-tile[aria-pressed=true]"));
    }

    [Fact]
    public async Task SelectingARunShowsItsDetail()
    {
        // Arrange
        var fixture = new MixedActivityFixture();
        await using var ui = fixture.Context;
        var tab = Render(ui, fixture.Owner);

        // Act
        tab.Find($"[data-run-id='{fixture.Run.Id}']").Click();

        // Assert
        Assert.Equal("briefing-run", tab.Find("#agent-run-detail h3").TextContent);
    }

    [Fact]
    public async Task SelectingASessionReplacesTheRunDetailAndSelection()
    {
        // Arrange
        var fixture = new MixedActivityFixture();
        await using var ui = fixture.Context;
        var tab = Render(ui, fixture.Owner);
        tab.Find($"[data-run-id='{fixture.Run.Id}']").Click();

        // Act
        tab.Find($"[data-session-id='{fixture.Session.Id}']").Click();

        // Assert
        Assert.Empty(tab.FindAll(".run-detail"));
        Assert.Equal([$"session-detail-{fixture.Session.Id}"], tab.RegionControlIds(PaneRegion.Detail));
        Assert.Equal("triage-session", tab.DetailHeading().TextContent);
        Assert.Equal("true", tab.Find($"[data-session-id='{fixture.Session.Id}']").GetAttribute("aria-current"));
        Assert.Null(tab.Find($"[data-run-id='{fixture.Run.Id}']").GetAttribute("aria-current"));
    }

    [Fact]
    public async Task AReloadKeepsTheFilterAndTheSelectedSession()
    {
        // Arrange
        var fixture = new MixedActivityFixture();
        await using var ui = fixture.Context;
        var tab = Render(ui, fixture.Owner);
        tab.Find($"[data-session-id='{fixture.Session.Id}']").Click();
        Button(tab.Find(".activity-filter"), "Sessions").Click();

        // Act
        fixture.Changes.Publish(fixture.Owner, ChangeTopic.Jobs);
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext(
            [new WorkItemProgress("job", "test", "Job", WorkItemStatus.Completed, 0, "", Now, [], [])], null, default, default,
            OwnerId: fixture.Owner)));

        // Assert
        tab.WaitForAssertion(() => fixture.History.Received(2).ListAsync(null, Arg.Any<CancellationToken>()));
        await fixture.Sessions.Received(2).ListAsync(Arg.Any<CancellationToken>());
        Assert.Equal("true", Button(tab.Find(".activity-filter"), "Sessions").GetAttribute("aria-pressed"));
        Assert.Equal("true", tab.Find($"[data-session-id='{fixture.Session.Id}']").GetAttribute("aria-current"));
        Assert.Equal("triage-session", tab.DetailHeading().TextContent);
    }

    private sealed class MixedActivityFixture
    {
        public MixedActivityFixture()
        {
            History.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([Run], null));
            History.ReadAsync(Run.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(Run, null, null));
            Sessions = AgentsTabTests.Sessions(Session);
            Context = CreateContext(History, Owner, out var changes);
            Changes = changes;
            Context.Services.AddSingleton(Sessions);
        }

        public Guid Owner { get; } = Guid.NewGuid();
        public AgentRunSummary Run { get; } = AgentsTabTests.Run(WorkItemStatus.Completed) with { Definition = "briefing-run" };
        public CopilotSessionSummary Session { get; } =
            AgentsTabTests.Session("triage-session", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        public IAgentRunHistory History { get; } = Substitute.For<IAgentRunHistory>();
        public ICopilotSessionsPaneSource Sessions { get; }
        public FakeOwnerChanges Changes { get; }
        public BunitContext Context { get; }
    }

    [Fact]
    public async Task ASessionLinkOpensActivityWithTheSessionSelected()
    {
        // Arrange
        var fixture = new LinkedSessionFixture();
        await using var ui = fixture.Context;

        // Act
        var tab = fixture.Render();

        // Assert
        Assert.Equal("Activity", tab.Find("[aria-label='Agents sections'] [aria-current=page]").TextContent);
        Assert.Equal("true", tab.Find($"[data-session-id='{fixture.Session.Id}']").GetAttribute("aria-current"));
        Assert.Equal("linked-session", tab.DetailHeading().TextContent);
        Assert.Equal("true", Button(tab.Find(".activity-filter"), "All activity").GetAttribute("aria-pressed"));
    }

    [Fact]
    public async Task ChoosingARunFromASessionLinkNavigatesToTheRun()
    {
        // Arrange
        var fixture = new LinkedSessionFixture();
        await using var ui = fixture.Context;
        var tab = fixture.Render();

        // Act
        tab.Find("[data-run-id]").Click();

        // Assert
        Assert.Equal(AgentsPaneView.Run(fixture.Run.Id), Assert.Single(fixture.Navigated));
    }

    [Theory]
    [InlineData("sessions", "Sessions")]
    [InlineData("runs", "Runs")]
    public async Task LegacyListLinksApplyTheirFilterWithoutASelection(string list, string filter)
    {
        // Arrange
        var fixture = new LinkedSessionFixture();
        await using var ui = fixture.Context;
        var tab = fixture.Render();

        // Act
        tab.Render(p => At(p, ui, fixture.Owner, new PaneDestination(AgentsPaneView.PaneId, list), fixture.Navigated));

        // Assert
        Assert.Equal("true", Button(tab.Find(".activity-filter"), filter).GetAttribute("aria-pressed"));
        Assert.Empty(tab.FindAll(".activity-row[aria-current]"));
    }

    private sealed class LinkedSessionFixture
    {
        public LinkedSessionFixture()
        {
            var history = Substitute.For<IAgentRunHistory>();
            history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([Run], null));
            Context = CreateContext(history, Owner, out _);
            Context.Services.AddSingleton(Sessions(Session));
        }

        public Guid Owner { get; } = Guid.NewGuid();
        public AgentRunSummary Run { get; } = AgentsTabTests.Run(WorkItemStatus.Completed);
        public CopilotSessionSummary Session { get; } =
            AgentsTabTests.Session("linked-session", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        public List<PaneDestination> Navigated { get; } = [];
        public BunitContext Context { get; }

        public IRenderedComponent<CascadingValue<PaneNavigation>> Render() =>
            RenderAt(Context, Owner, AgentsPaneView.Session(Session.Id), Navigated);
    }

    [Fact]
    public async Task OneSourceFailingKeepsTheOtherVisible()
    {
        var owner = Guid.NewGuid();
        var run = Run(WorkItemStatus.Completed);
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([run], null));
        var sessions = Substitute.For<ICopilotSessionsPaneSource>();
        sessions.ListAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<CopilotSessionSummary>>(_ => throw new TimeoutException());
        await using var ui = CreateContext(history, owner, out _);
        ui.Services.AddSingleton(sessions);
        ui.Services.GetRequiredService<IPaneFailures>().IsTransient(Arg.Any<TimeoutException>()).Returns(true);
        var tab = Render(ui, owner);

        Assert.Equal("Agent sessions are temporarily unavailable.", tab.Find("[data-state='sessions-load-failed'] p").TextContent.Trim());
        Assert.Single(tab.FindAll("[data-run-id]"));
        Assert.Empty(tab.FindAll("[data-state='runs-load-failed'], [data-state='activity-loading']"));
    }

    [Fact]
    public async Task ShowingOlderRunsCountsTheirProgress()
    {
        // Arrange
        var fixture = new OlderRunsFixture();
        await using var ui = fixture.Context;
        var tab = Render(ui, fixture.Owner);

        // Act
        OlderRuns(tab).Click();

        // Assert
        Assert.Equal("1", tab.Find("[data-tile=RunsInProgress] .activity-tile__count").TextContent);
    }

    [Fact]
    public async Task ReloadsRefreshOlderRunsAlreadyShown()
    {
        // Arrange
        var fixture = new OlderRunsFixture();
        await using var ui = fixture.Context;
        var tab = Render(ui, fixture.Owner);
        OlderRuns(tab).Click();
        fixture.Older = fixture.Older with { Status = WorkItemStatus.Completed, CompletedAt = Now };

        // Act
        fixture.Changes.Publish(fixture.Owner, ChangeTopic.Jobs);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("0", tab.Find("[data-tile=RunsInProgress] .activity-tile__count").TextContent));
        Assert.Equal(["Run newest", "Run older"], Rows(tab));
        Assert.Equal("Completed", tab.FindAll(".activity-row .status-chip")[1].TextContent);
        Assert.Empty(tab.FindAll(".activity-list__older"));
    }

    private sealed class OlderRunsFixture
    {
        public OlderRunsFixture()
        {
            var newest = Run(WorkItemStatus.Completed) with { Definition = "newest" };
            var history = Substitute.For<IAgentRunHistory>();
            history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([newest], 50));
            history.ListAsync(50, Arg.Any<CancellationToken>()).Returns(_ => new AgentRunPage([Older], null));
            Context = CreateContext(history, Owner, out var changes);
            Changes = changes;
        }

        public Guid Owner { get; } = Guid.NewGuid();
        public AgentRunSummary Older { get; set; } =
            Run(WorkItemStatus.Running) with { Definition = "older", CreatedAt = Now.AddHours(-2), CompletedAt = null };
        public FakeOwnerChanges Changes { get; }
        public BunitContext Context { get; }
    }

    [Fact]
    public async Task ShowingOlderRunsShowsTheyAreLoading()
    {
        // Arrange
        var fixture = new DiscardedOlderPageFixture();
        await using var ui = fixture.Context;
        var tab = Render(ui, fixture.Owner);

        // Act
        OlderRuns(tab).Click();

        // Assert
        Assert.Equal("Loading older runs…", OlderRuns(tab).TextContent.Trim());
    }

    [Fact]
    public async Task AnOlderPageThatNoLongerFollowsTheRefreshedRunsIsDiscarded()
    {
        // Arrange
        var fixture = new DiscardedOlderPageFixture();
        await using var ui = fixture.Context;
        var tab = Render(ui, fixture.Owner);
        OlderRuns(tab).Click();
        fixture.Changes.Publish(fixture.Owner, ChangeTopic.Jobs);
        tab.WaitForAssertion(() => Assert.Equal(["Run first", "Run second"], Rows(tab)));

        // Act
        await tab.InvokeAsync(() => fixture.Pending.SetResult(new AgentRunPage([fixture.Stale], null)));

        // Assert
        Assert.Equal(["Run first", "Run second"], Rows(tab));
        Assert.Equal("Show older runs", OlderRuns(tab).TextContent.Trim());
    }

    private sealed class DiscardedOlderPageFixture
    {
        public DiscardedOlderPageFixture()
        {
            var first = Run(WorkItemStatus.Completed) with { Definition = "first" };
            var second = Run(WorkItemStatus.Completed) with { Definition = "second", CreatedAt = Now.AddHours(-1) };
            var history = Substitute.For<IAgentRunHistory>();
            history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(
                new AgentRunPage([first], 50), new AgentRunPage([first, second], 40));
            history.ListAsync(50, Arg.Any<CancellationToken>()).Returns(Pending.Task);
            Context = CreateContext(history, Owner, out var changes);
            Changes = changes;
        }

        public Guid Owner { get; } = Guid.NewGuid();
        public AgentRunSummary Stale { get; } = Run(WorkItemStatus.Completed) with { Definition = "stale", CreatedAt = Now.AddHours(-2) };
        public TaskCompletionSource<AgentRunPage> Pending { get; } = new();
        public FakeOwnerChanges Changes { get; }
        public BunitContext Context { get; }
    }

    [Fact]
    public async Task AFailedOlderPageShowsItsOwnRetryState()
    {
        // Arrange
        await using var ui = CreateFailedOlderPageContext(out var owner, out _);
        var tab = Render(ui, owner);

        // Act
        OlderRuns(tab).Click();

        // Assert
        Assert.Empty(tab.FindAll("[data-state='runs-load-failed']"));
        Assert.NotNull(tab.Find("[data-state='older-runs-load-failed'] button"));
    }

    [Fact]
    public async Task AFailedOlderPageRetriesThatPage()
    {
        // Arrange
        await using var ui = CreateFailedOlderPageContext(out var owner, out var history);
        var tab = Render(ui, owner);
        OlderRuns(tab).Click();

        // Act
        tab.Find("[data-state='older-runs-load-failed'] button").Click();

        // Assert
        Assert.Equal(["Run newest", "Run older"], Rows(tab));
        Assert.Empty(tab.FindAll("[data-state='older-runs-load-failed']"));
        await history.Received(1).ListAsync(null, Arg.Any<CancellationToken>());
    }

    private static BunitContext CreateFailedOlderPageContext(out Guid owner, out IAgentRunHistory history)
    {
        owner = Guid.NewGuid();
        var newest = Run(WorkItemStatus.Completed) with { Definition = "newest" };
        var older = Run(WorkItemStatus.Completed) with { Definition = "older", CreatedAt = Now.AddHours(-2) };
        history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([newest], 50));
        history.ListAsync(50, Arg.Any<CancellationToken>()).Returns(
            Task.FromException<AgentRunPage>(new TimeoutException()), Task.FromResult(new AgentRunPage([older], null)));
        var ui = CreateContext(history, owner, out _);
        ui.Services.GetRequiredService<IPaneFailures>().IsTransient(Arg.Any<TimeoutException>()).Returns(true);
        return ui;
    }

    private static AngleSharp.Dom.IElement OlderRuns<TComponent>(IRenderedComponent<TComponent> tab) where TComponent : IComponent =>
        tab.Find(".activity-list__older");

    [Fact]
    public async Task EachSourceShowsAsSoonAsItLoads()
    {
        var owner = Guid.NewGuid();
        var run = Run(WorkItemStatus.Completed);
        var pending = new TaskCompletionSource<IReadOnlyList<CopilotSessionSummary>>();
        var history = Substitute.For<IAgentRunHistory>();
        var runs = new TaskCompletionSource<AgentRunPage>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(runs.Task);
        var sessions = Substitute.For<ICopilotSessionsPaneSource>();
        sessions.ListAsync(Arg.Any<CancellationToken>()).Returns(pending.Task);
        await using var ui = CreateContext(history, owner, out _);
        ui.Services.AddSingleton(sessions);
        var tab = Render(ui, owner);
        Assert.Equal("Loading agent activity…", tab.Find("[data-state='activity-loading']").TextContent.Trim());

        await tab.InvokeAsync(() => runs.SetResult(new AgentRunPage([run], null)));
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll("[data-run-id]")));
        Assert.Equal("Loading agent sessions…", tab.Find("[data-state='activity-loading']").TextContent.Trim());
    }

    private static string[] Rows(IRenderedComponent<AgentsTab> tab) => [.. tab.FindAll(".activity-row").Select(row =>
        $"{row.QuerySelector(".activity-row__kind")!.TextContent} {row.QuerySelector(".activity-row__title")!.TextContent}")];

    private static CopilotSessionSummary Session(string agent, CopilotSessionState status, DateTimeOffset started, DateTimeOffset? ended = null) =>
        new(Guid.NewGuid(), $"job-{agent}", $"Job {agent}", null, 1, agent, null, status, started, ended);

    private static ICopilotSessionsPaneSource Sessions(params CopilotSessionSummary[] summaries)
    {
        var sessions = Substitute.For<ICopilotSessionsPaneSource>();
        sessions.ListAsync(Arg.Any<CancellationToken>()).Returns(summaries);
        foreach (var summary in summaries)
        {
            sessions.ReadAsync(summary.Id, Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(new CopilotSessionEventPage(summary, [], false));
        }
        return sessions;
    }

    private static IRenderedComponent<CascadingValue<PaneNavigation>> RenderAt(BunitContext ui, Guid owner,
        PaneDestination destination, List<PaneDestination> navigated) =>
        ui.Render<CascadingValue<PaneNavigation>>(p => At(p, ui, owner, destination, navigated));

    private static void At(ComponentParameterCollectionBuilder<CascadingValue<PaneNavigation>> parameters, BunitContext ui,
        Guid owner, PaneDestination destination, List<PaneDestination> navigated) =>
        parameters.Add(c => c.Value, new PaneNavigation(destination, EventCallback.Factory.Create<PaneDestination>(ui, navigated.Add)))
            .AddChildContent<AgentsTab>(child => child
                .Add(tab => tab.Title, "Agents")
                .Add(tab => tab.Context, new([], null, default, default, OwnerId: owner)));

    private static AgentRunSummary Run(WorkItemStatus status) => new(Guid.NewGuid(), "briefing", "v2", "Scheduled",
        status, Now.AddMinutes(-5), Now.AddMinutes(-4), Now, Now, false, status.ToString());

    [Fact]
    public async Task LinkedNodeTracksOwnerProgressAndShowsRepeatedCallsOnlyWithTheirPublishedDetails()
    {
        var owner = Guid.NewGuid();
        var run = Run(WorkItemStatus.Running) with { CompletedAt = null };
        var child = new AgentRunNode(1, "Research", true, "v1", AgentRunCallStatus.Running) { Working = true };
        var first = new AgentRunCall(AgentRunCallStatus.Completed, Now.AddMinutes(-2), Now.AddMinutes(-1), 1)
        {
            ToolCalls = 2, Sources = [new("Source A")], OutputExcerpt = "<script>first</script>"
        };
        var second = new AgentRunCall(AgentRunCallStatus.Running, Now, null, 0) { OutputExcerpt = "Second excerpt." };
        child = child with { Calls = [first, second] };
        var root = new AgentRunNode(0, "Briefing", false, "2", AgentRunCallStatus.Running)
        {
            Children = [child, new(2, "Optional", false, "1", AgentRunCallStatus.NotCalled)]
        };
        var detail = new AgentRunDetail(run, null, null) { Tree = root };
        var source = Substitute.For<IAgentRunHistory>();
        source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        source.ReadAsync(run.Id, Arg.Any<CancellationToken>()).Returns(_ => detail);
        await using var ui = CreateContext(source, owner, out var changes);
        var navigated = new List<PaneDestination>();
        var destination = AgentsPaneView.RunNode(run.Id, child.Id);
        var tab = RenderAt(ui, owner, destination, navigated);
        const string calls = "[aria-label='Selected agent calls']";

        Assert.Contains("Research", tab.Find("[role=treeitem][aria-selected=true]").TextContent);
        Assert.Equal("Working: Research", tab.Find("[aria-live=polite].visually-hidden").TextContent);
        Assert.Contains("2 calls", tab.Find("[data-working=true]").TextContent);
        Assert.Contains("Not called", tab.FindAll("[role=treeitem]")[2].TextContent);
        Assert.DoesNotContain("first", tab.Find(calls).TextContent);
        Assert.DoesNotContain("Source A", tab.Find(calls).TextContent);
        Assert.DoesNotContain("Tool calls", tab.Find(calls).TextContent);

        detail = detail with
        {
            Run = run with { Status = WorkItemStatus.Completed },
            Tree = root with
            {
                Status = AgentRunCallStatus.Completed,
                Children = [child with
                {
                    Status = AgentRunCallStatus.Completed, Working = false,
                    Calls = [first, second with { Status = AgentRunCallStatus.Completed, CompletedAt = Now }]
                }, root.Children[1]]
            }
        };
        changes.Publish(owner, ChangeTopic.Jobs);
        tab.WaitForAssertion(() => Assert.Equal(["<script>first</script>", "Second excerpt."],
            tab.FindAll($"{calls} .run-tree-excerpt").Select(element => element.TextContent)));
        Assert.Empty(tab.FindAll($"{calls} script"));
        Assert.Contains("Source A", tab.Find(calls).TextContent);
        tab.FindAll("[role=treeitem]")[2].KeyDown("Enter");
        Assert.Equal(AgentsPaneView.RunNode(run.Id, 2), Assert.Single(navigated));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedRunShowsTheErrorWithoutPublishingCallOutput(bool singleNode)
    {
        var run = Run(WorkItemStatus.Failed) with { Message = "The run lost access to an approved source." };
        var failed = new AgentRunNode(0, "Briefing", false, "2", AgentRunCallStatus.Failed)
        {
            Calls = [new(AgentRunCallStatus.Failed, Now.AddMinutes(-1), Now, 1) { OutputExcerpt = "Do not render this." }]
        };
        var root = singleNode ? failed : failed with { Children = [failed with { Id = 1, Title = "Research" }] };
        var source = Substitute.For<IAgentRunHistory>();
        source.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        source.ReadAsync(run.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(run, null, null) { Tree = root });
        var owner = Guid.NewGuid();
        await using var ui = CreateContext(source, owner, out _);
        var tab = RenderAt(ui, owner, AgentsPaneView.RunNode(run.Id, singleNode ? 0 : 1), []);

        Assert.Equal(singleNode ? 1 : 2, tab.FindAll("[role=treeitem]").Count);
        var calls = tab.Find("[aria-label='Selected agent calls']");
        Assert.Contains(run.Message, calls.TextContent);
        Assert.DoesNotContain("Do not render this.", calls.TextContent);
        Assert.Contains("Current outcome", tab.Find("[aria-label='Run details']").TextContent);
    }

    [Fact]
    public async Task CopiesBuiltInSourceSelectionsAndAllowsEditingThePrivateDraft()
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var catalog = Substitute.For<IBuiltInAgents>();
        catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BuiltInAgentsPage(
            [new("plugin.brief", "1", "Brief", "Summarize sources.",
                [new("plugin.feed", "Feed reader", "Read feed.", true, [new("feed-1", "Selected feed")])], 1)], null));
        var agents = Substitute.For<IPrivateAgents>();
        IReadOnlyList<BuiltInSourceOption> options = [new("feed-1", "Selected feed")];
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(async call => new PrivateAgentsPage([],
            [new("plugin.feed", "Feed reader", "Read feed.", "Public feed",
                options, false, null)], null) { BuiltInAgents = (await catalog.LoadAsync(call.Arg<CancellationToken>())).Agents });
        agents.PrepareCopyAsync(Arg.Is<BuiltInAgentCopy>(copy => copy.Id == "plugin.brief"
                && copy.Version == "1" && copy.Sources["plugin.feed"] == "feed-1"), Arg.Any<CancellationToken>())
            .Returns(new PrivateAgentDraft(null, null, "Brief", "Summarize sources.", [new("plugin.feed", true, "feed-1")]));
        await using var ui = CreateContext(history, owner, out _, catalog, agents);
        var tab = Render(ui, owner);

        Show(tab, "My agents");
        SelectBuiltIn(tab);
        tab.Find(".built-in-source select").Change("feed-1");
        Button(tab.Find("section[aria-label='Built-in agent details']"), "Duplicate").Click();
        AssertView(tab, "My agents");
        ui.JSInterop.VerifyFocusAsyncInvoke();
        var section = () => tab.Find("section[aria-label='My agents']");
        Assert.Contains("Feed reader source (Public feed)", section().TextContent);
        Assert.Equal("Brief", section().QuerySelector("input[maxlength='160']")!.GetAttribute("value"));
        section().QuerySelector("input[maxlength='160']")!.Change("Private brief");
        section().QuerySelector("textarea")!.Change("Use my instructions.");
        options = [.. options, new("feed-2", "Newly connected feed")];
        Button(section(), "Refresh my agents and sources").Click();
        Assert.Contains("Newly connected feed", section().TextContent);
        Assert.Equal("Private brief", section().QuerySelector("input[maxlength='160']")!.GetAttribute("value"));

        // The draft is kept by the controller while another view is open.
        Show(tab, "Schedules");
        Assert.Empty(tab.FindAll("textarea"));
        Show(tab, "My agents");
        Assert.Empty(tab.FindAll("section[aria-label='Built-in agent details']"));
        Assert.Equal("Private brief", section().QuerySelector("input[maxlength='160']")!.GetAttribute("value"));
        Assert.Equal("Use my instructions.", section().QuerySelector("textarea")!.GetAttribute("value"));
        await agents.Received(1).PrepareCopyAsync(Arg.Any<BuiltInAgentCopy>(), Arg.Any<CancellationToken>());

        Button(section(), "Save agent").Click();

        await agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft =>
            draft.Id == null && draft.Revision == null && draft.Title == "Private brief" && draft.Instructions == "Use my instructions."
            && draft.Tools.Count == 1 && draft.Tools[0] == new PrivateAgentToolDraft("plugin.feed", true, "feed-1")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CameraImageAccessIsAnOffByDefaultOptInThatExplainsHostedInference()
    {
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var saved = new PrivateAgentDraft(id, 1, "Commute", "Check the camera.", [new("plugin.camera", true, "cam-1")]);
        var agents = Substitute.For<IPrivateAgents>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new PrivateAgentsPage([new(saved, false, []) { ViewsImages = saved.Tools.Any(tool => tool.AllowImages) }],
        [
            new("plugin.camera", "Traffic camera", "Read a camera.", "Saved traffic camera", [new("cam-1", "Summit")], false, null)
            {
                ImageOptIn = "Let this agent view camera images"
            },
            new("plugin.feed", "Feed reader", "Read feed.", "Public feed", [new("feed-1", "Selected feed")], false, null)
        ], null));
        await using var ui = CreateContext(history, owner, out _, agents: agents);
        var tab = Render(ui, owner);

        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Assert.Empty(tab.FindAll("[data-image-notice]"));
        Button(tab.Find("section[aria-label='My agents']"), "Edit").Click();
        var optIn = tab.Find("input[data-image-opt-in='plugin.camera']");
        Assert.False(optIn.HasAttribute("checked"));
        Assert.Contains("Let this agent view camera images", tab.Markup);
        Assert.Contains("sent to the hosted AI service", optIn.ParentElement!.NextElementSibling!.TextContent);
        tab.Find(".agent-tool-picker select").Change("plugin.feed");
        Button(tab.Find("section[aria-label='My agents']"), "Add tool").Click();
        Assert.Single(tab.FindAll("input[data-image-opt-in]"));

        tab.Find("input[data-image-opt-in='plugin.camera']").Change(true);
        Button(tab.Find("section[aria-label='My agents']"), "Save agent").Click();

        await agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft => draft.Tools.Count == 2
            && draft.Tools[0] == new PrivateAgentToolDraft("plugin.camera", true, "cam-1") { AllowImages = true }
            && !draft.Tools[1].AllowImages), Arg.Any<CancellationToken>());

        saved = saved with { Tools = [saved.Tools[0] with { AllowImages = true }] };
        Button(tab.Find("section[aria-label='My agents']"), "Refresh my agents and sources").Click();
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Assert.Contains("Summit (can view images)", tab.Markup);
        Assert.Contains("Each image it views is sent to the hosted AI service", tab.Find("[data-image-notice]").TextContent);
    }

    [Fact]
    public async Task ShowsRevokedSourcesAndDoesNotRunAnArchivedDefinition()
    {
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var draft = new PrivateAgentDraft(id, 2, "Personal summary", "Summarize.", [new("plugin.feed", true, "feed-1")]);
        var card = new PrivateAgentCard(draft, false, ["plugin.feed"]);
        var agents = Substitute.For<IPrivateAgents>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new PrivateAgentsPage([card],
            [new("plugin.feed", "Feed reader", "Read feed.", "Public feed", [], false, "Refresh News.")], null));
        agents.ArchiveAsync(id, 2, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            card = card with { Archived = true };
            return Task.CompletedTask;
        });
        await using var ui = CreateContext(history, owner, out _, agents: agents);
        var tab = Render(ui, owner);

        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Assert.Contains("Source unavailable or access revoked", tab.Markup);
        Assert.True(tab.FindAll("button").Single(button => button.TextContent.Trim() == "Run private agent").HasAttribute("disabled"));
        tab.FindAll("button").Single(button => button.TextContent.Trim() == "Archive").Click();
        tab.FindAll("button").Single(button => button.TextContent.Trim() == "Confirm archive").Click();

        await agents.Received(1).ArchiveAsync(id, 2, Arg.Any<CancellationToken>());
        Assert.Contains("Archived agents can't start new runs.", tab.Markup);
        Assert.DoesNotContain("Run private agent", tab.Markup);
    }

    [Fact]
    public async Task MyAgentsShowsNoTreeUntilAPrivateAgentIsSelected()
    {
        // Arrange
        await using var ui = CreateReviewTreeContext(out var owner);
        var tab = Render(ui, owner);

        // Act
        Show(tab, "My agents");

        // Assert
        Assert.Empty(tab.FindAll("[role=tree]"));
    }

    [Fact]
    public async Task SelectingAPrivateAgentShowsItsTreeInTheMainRegion()
    {
        // Arrange
        await using var ui = CreateReviewTreeContext(out var owner);
        var tab = Render(ui, owner);
        Show(tab, "My agents");

        // Act
        tab.Find("ul[aria-label='Agent definitions'] button").Click();

        // Assert
        Assert.Equal(PaneRegion.Main, tab.RegionOf("private-agent-tree"));
        var tree = tab.Find("section[aria-label='Agent tree for Weekly review'] [role=tree]");
        Assert.Equal(2, tree.QuerySelectorAll("[role=treeitem]").Length);
        Assert.Contains("Needs review", tree.TextContent);
    }

    [Fact]
    public async Task ATreeNodeNeedingReviewOpensTheEditor()
    {
        // Arrange
        await using var ui = CreateReviewTreeContext(out var owner);
        var tab = Render(ui, owner);
        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();

        // Act
        tab.Find("section[aria-label='Agent tree for Weekly review'] .agent-tree__edit").Click();

        // Assert
        Assert.Equal("Edit revision 2", tab.Find("section[aria-label='My agents'] legend").TextContent);
        Assert.Contains("Needs review", tab.Find("section[aria-label='Draft agent tree for Weekly review']").TextContent);
        ui.JSInterop.VerifyFocusAsyncInvoke();
    }

    private static BunitContext CreateReviewTreeContext(out Guid owner)
    {
        owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var pin = new AgentSubagentDraft("news_digest", "Summarizes news.", "news.digest", "1") { BuiltInFingerprint = "old" };
        var definition = new PrivateAgentDraft(Guid.NewGuid(), 2, "Weekly review", "Review the week.", []) { Subagents = [pin] };
        var agents = Substitute.For<IPrivateAgents>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage(
            [new(definition, false, []) { Subagents = [new(pin, null, AgentSubagentStatus.NeedsReview, []) { Unavailable = true }] }], [], null));
        return CreateContext(history, owner, out _, agents: agents);
    }

    [Fact]
    public async Task ANestedPinOpensTheEditorOfTheAgentThatHoldsIt()
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var helper = new PrivateAgentDraft(Guid.NewGuid(), 3, "Helper", "Help.", []);
        var root = new PrivateAgentDraft(Guid.NewGuid(), 2, "Weekly review", "Review the week.", []);
        var missing = new AgentSubagentState(new("news_digest", "Summarizes news.", "news.digest", "1") { BuiltInFingerprint = "old" },
            null, AgentSubagentStatus.NeedsReview, []) { Unavailable = true };
        var pin = new AgentSubagentState(new("helper", "Helps.", $"private:{helper.Id}", "3"), "Helper",
            AgentSubagentStatus.NeedsReview, [missing]);
        var agents = Substitute.For<IPrivateAgents>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage(
            [new(root, false, []) { Subagents = [pin] }, new(helper, false, []) { Subagents = [missing] }], [], null));
        await using var ui = CreateContext(history, owner, out _, agents: agents);
        var tab = Render(ui, owner);

        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        var edit = Assert.Single(tab.FindAll("[role=tree] .agent-tree__edit"), button =>
            button.GetAttribute("aria-label") == "Open editor for Helper");
        edit.Click();

        Assert.Equal("Edit revision 3", tab.Find("section[aria-label='My agents'] legend").TextContent);
    }

    [Fact]
    public async Task DraftTreeOpensAnotherEditorDirectlyWhenNothingChanged()
    {
        var (ui, tab) = RenderNestedReview();
        await using var _ = ui;
        Button(tab.Find("section[aria-label='My agents']"), "Edit").Click();

        HelperEditor(tab).Click();

        Assert.Equal("Edit revision 3", tab.Find("section[aria-label='My agents'] legend").TextContent);
        Assert.DoesNotContain("Discard your unsaved changes", tab.Markup);
    }

    [Fact]
    public async Task DraftTreeConfirmsBeforeDiscardingUnsavedChangesAndKeepingEditingKeepsThem()
    {
        var (ui, tab) = RenderNestedReview();
        await using var _ = ui;
        var section = () => tab.Find("section[aria-label='My agents']");
        Button(section(), "Edit").Click();
        section().QuerySelector("input[maxlength='160']")!.Change("Changed review");

        HelperEditor(tab).Click();
        Assert.Contains("Discard your unsaved changes and open the editor for Helper?", section().TextContent);
        Assert.Equal("Edit revision 2", section().QuerySelector("legend")!.TextContent);

        Button(section(), "Keep editing").Click();
        Assert.DoesNotContain("Discard your unsaved changes", section().TextContent);
        Assert.Equal("Changed review", section().QuerySelector("input[maxlength='160']")!.GetAttribute("value"));

        HelperEditor(tab).Click();
        Button(section(), "Discard changes and open").Click();
        Assert.Equal("Edit revision 3", section().QuerySelector("legend")!.TextContent);
        Assert.Equal("Helper", section().QuerySelector("input[maxlength='160']")!.GetAttribute("value"));
    }

    private static AngleSharp.Dom.IElement HelperEditor(IRenderedComponent<AgentsTab> tab) =>
        Assert.Single(tab.FindAll("[role=tree] .agent-tree__edit"), button => button.GetAttribute("aria-label") == "Open editor for Helper");

    private static (BunitContext Ui, IRenderedComponent<AgentsTab> Tab) RenderNestedReview()
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var helper = new PrivateAgentDraft(Guid.NewGuid(), 3, "Helper", "Help.", []);
        var missing = new AgentSubagentState(new("news_digest", "Summarizes news.", "news.digest", "1") { BuiltInFingerprint = "old" },
            null, AgentSubagentStatus.NeedsReview, []) { Unavailable = true };
        var helperPin = new AgentSubagentDraft("helper", "Helps.", $"private:{helper.Id:N}", "3");
        var root = new PrivateAgentDraft(Guid.NewGuid(), 2, "Weekly review", "Review the week.", []) { Subagents = [helperPin] };
        var agents = Substitute.For<IPrivateAgents>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage(
            [new(root, false, []) { Subagents = [new(helperPin, "Helper", AgentSubagentStatus.NeedsReview, [missing])] },
             new(helper, false, []) { Subagents = [missing] }], [], null));
        var ui = CreateContext(history, owner, out _, agents: agents);
        var tab = Render(ui, owner);
        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        return (ui, tab);
    }

    [Fact]
    public async Task SelectingABuiltInAgentShowsItAsOneNodeWithItsSources()
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var catalog = Substitute.For<IBuiltInAgents>();
        catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BuiltInAgentsPage(
            [new("plugin.brief", "1", "Brief", "Summarize sources.",
                [new("plugin.feed", "Feed reader", "Read feed.", true, [new("feed-1", "Selected feed")])], 1)], null));
        await using var ui = CreateContext(history, owner, out _, catalog);
        var tab = Render(ui, owner);

        Show(tab, "My agents");
        SelectBuiltIn(tab);
        tab.Find(".built-in-source select").Change("feed-1");

        var node = Assert.Single(tab.FindAll("section[aria-label='Agent tree for Brief'] [role=treeitem]"));
        Assert.Contains("Feed reader: Selected feed", node.TextContent);
        Assert.Contains("Current", node.TextContent);
    }

    [Fact]
    public async Task MyAgentsListsBothPrivateAndBuiltInAgents()
    {
        // Arrange
        await using var fixture = new RemovedTemplateFixture();

        // Act
        Show(fixture.Tab, "My agents");

        // Assert
        Assert.Equal(2, fixture.Tab.FindAll("[aria-label='Agent definitions'] li").Count);
        Assert.Equal("Built-in", fixture.Tab.Find(".built-in-badge").TextContent);
    }

    [Fact]
    public async Task ABuiltInAgentCannotBeEdited()
    {
        // Arrange
        await using var fixture = new RemovedTemplateFixture();
        Show(fixture.Tab, "My agents");

        // Act
        SelectBuiltIn(fixture.Tab);

        // Assert
        Assert.DoesNotContain(fixture.Tab.FindAll("button"), button => button.TextContent.Trim() == "Edit");
    }

    [Fact]
    public async Task RemovingABuiltInAgentAsksForConfirmationFirst()
    {
        // Arrange
        await using var fixture = new RemovedTemplateFixture();
        fixture.SelectBuiltIn();

        // Act
        fixture.Click("Remove");

        // Assert
        Assert.Contains("active schedules will keep running", fixture.Tab.Markup);
        Assert.False(fixture.Hidden);
    }

    [Fact]
    public async Task KeepingABuiltInAgentLeavesItInMyAgents()
    {
        // Arrange
        await using var fixture = new RemovedTemplateFixture();
        fixture.SelectBuiltIn();
        fixture.Click("Remove");

        // Act
        fixture.Click("Keep agent");

        // Assert
        Assert.False(fixture.Hidden);
        Assert.NotNull(fixture.Tab.Find(".built-in-badge"));
    }

    [Fact]
    public async Task ConfirmingRemovalHidesTheBuiltInAgent()
    {
        // Arrange
        await using var fixture = new RemovedTemplateFixture();
        fixture.SelectBuiltIn();
        fixture.Click("Remove");

        // Act
        fixture.Click("Confirm removal");

        // Assert
        Assert.True(fixture.Hidden);
        Assert.Empty(fixture.Tab.FindAll(".built-in-badge"));
        Assert.Contains("Private fixture", fixture.Tab.Find("[aria-label='Agent definitions']").TextContent);
    }

    [Fact]
    public async Task TheTemplateListMarksRemovedTemplates()
    {
        // Arrange
        await using var fixture = await RemovedTemplateFixture.RemovedAsync();
        fixture.Click("New agent");

        // Act
        fixture.Click("Start from a template");

        // Assert
        Assert.Contains("Removed from My agents", fixture.Tab.Find("[aria-label='Built-in templates']").TextContent);
    }

    [Fact]
    public async Task CopyingARemovedTemplateFillsTheEditorWithoutSavingOrRestoringIt()
    {
        // Arrange
        await using var fixture = await RemovedTemplateFixture.RemovedAsync();
        fixture.OpenTemplates();

        // Act
        fixture.Click("Create a private copy");

        // Assert
        Assert.Equal(fixture.BuiltIn.Title, fixture.Tab.Find("input[maxlength='160']").GetAttribute("value"));
        Assert.True(fixture.Hidden);
        await fixture.Agents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AddingARemovedTemplateBackSelectsItInMyAgents()
    {
        // Arrange
        await using var fixture = await RemovedTemplateFixture.RemovedAsync();
        fixture.OpenTemplates();
        fixture.Click("Create a private copy");
        fixture.Click("Cancel");
        fixture.OpenTemplates();

        // Act
        fixture.Click("Add back to My agents");

        // Assert
        Assert.False(fixture.Hidden);
        Assert.Equal(2, fixture.Tab.FindAll("[aria-label='Agent definitions'] li").Count);
        Assert.Equal("true", fixture.Tab.Find(".built-in-badge").ParentElement!.GetAttribute("aria-current"));
        await fixture.Catalog.Received(1).SetHiddenAsync(fixture.BuiltIn.Id, fixture.BuiltIn.Version, false, Arg.Any<CancellationToken>());
    }

    private sealed class RemovedTemplateFixture : IAsyncDisposable
    {
        private readonly BunitContext _ui;

        public RemovedTemplateFixture()
        {
            var owner = Guid.NewGuid();
            var history = Substitute.For<IAgentRunHistory>();
            history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
            var draft = new PrivateAgentDraft(Guid.NewGuid(), 1, "Private fixture", "Read fixture notes.", []);
            Agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new PrivateAgentsPage([new(draft, false, [])], [], null)
            {
                BuiltInAgents = [BuiltIn with { Hidden = Hidden }],
            });
            Catalog.SetHiddenAsync(BuiltIn.Id, BuiltIn.Version, Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Hidden = call.Arg<bool>();
                    return Task.FromResult<string?>(null);
                });
            Agents.PrepareCopyAsync(Arg.Is<BuiltInAgentCopy>(copy => copy.Id == BuiltIn.Id && copy.Version == BuiltIn.Version
                && copy.Sources.Count == 0), Arg.Any<CancellationToken>())
                .Returns(new PrivateAgentDraft(null, null, BuiltIn.Title, "Summarize fixture sources.", []));
            _ui = CreateContext(history, owner, out _, Catalog, Agents);
            Tab = Render(_ui, owner);
        }

        public BuiltInAgentCard BuiltIn { get; } =
            new("fixture.brief", "1", "Fixture briefing", "Summarize fixture sources.", [], 0);
        public IBuiltInAgents Catalog { get; } = Substitute.For<IBuiltInAgents>();
        public IPrivateAgents Agents { get; } = Substitute.For<IPrivateAgents>();
        public bool Hidden { get; private set; }
        public IRenderedComponent<AgentsTab> Tab { get; }

        public static Task<RemovedTemplateFixture> RemovedAsync()
        {
            var fixture = new RemovedTemplateFixture();
            fixture.SelectBuiltIn();
            fixture.Click("Remove");
            fixture.Click("Confirm removal");
            return Task.FromResult(fixture);
        }

        public void SelectBuiltIn()
        {
            Show(Tab, "My agents");
            AgentsTabTests.SelectBuiltIn(Tab);
        }

        public void OpenTemplates()
        {
            Click("New agent");
            Click("Start from a template");
        }

        public void Click(string text) => Tab.FindAll("button").Single(button => button.TextContent.Trim() == text).Click();

        public ValueTask DisposeAsync() => _ui.DisposeAsync();
    }

    [Fact]
    public async Task EditingAPrivateAgentFlagsASubagentWithAnAvailableUpdate()
    {
        // Arrange
        var fixture = new SubagentFixture();
        await using var ui = CreateContext(fixture.History, fixture.Owner, out _, agents: fixture.Agents);
        var tab = Render(ui, fixture.Owner);
        OpenPrivateAgent(tab);

        // Act
        Button(tab.Find("section[aria-label='My agents']"), "Edit").Click();

        // Assert
        Assert.Contains("Update available", SubagentRow(tab, 0).TextContent);
        Assert.Contains("Helper", DraftTree(tab).TextContent);
        Assert.Contains("Private agent, Revision 1", DraftTree(tab).TextContent);
    }

    [Fact]
    public async Task UpdatingASubagentPinsItsNewRevisionInTheDraft()
    {
        // Arrange
        var fixture = new SubagentFixture();
        await using var ui = CreateContext(fixture.History, fixture.Owner, out _, agents: fixture.Agents);
        var tab = Render(ui, fixture.Owner);
        OpenPrivateAgentEditor(tab);

        // Act
        Button(SubagentRow(tab, 0), "Update").Click();

        // Assert
        Assert.Contains("New helper", DraftTree(tab).TextContent);
        Assert.DoesNotContain("Update available", SubagentRow(tab, 0).TextContent);
    }

    [Fact]
    public async Task ChoosingASourceForANewSubagentShowsItInTheDraftWithoutSaving()
    {
        // Arrange
        var fixture = new SubagentFixture();
        await using var ui = CreateContext(fixture.History, fixture.Owner, out _, agents: fixture.Agents);
        var tab = Render(ui, fixture.Owner);
        OpenPrivateAgentEditor(tab);
        Button(SubagentRow(tab, 0), "Update").Click();
        Button(tab.Find("section[aria-label='My agents']"), "Add subagent").Click();
        SubagentRow(tab, 1).QuerySelector("select")!.Change(Option(SubagentRow(tab, 1), "Brief (built-in, version v2)"));
        SubagentRow(tab, 1).QuerySelector("input[maxlength='64']")!.Change("brief");
        SubagentRow(tab, 1).QuerySelector("input[maxlength='512']")!.Change("Summarize the selected feed.");

        // Act
        SubagentRow(tab, 1).QuerySelectorAll("select")[1].Change("feed-1");

        // Assert
        Assert.Contains("Feed reader: Selected feed", DraftTree(tab).TextContent);
        await fixture.Agents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MovingASubagentUpReordersTheDraft()
    {
        // Arrange
        var fixture = new SubagentFixture();
        await using var ui = CreateContext(fixture.History, fixture.Owner, out _, agents: fixture.Agents);
        var tab = Render(ui, fixture.Owner);
        AddBriefSubagent(tab);

        // Act
        tab.Find("button[aria-label='Move subagent 2 up']").Click();

        // Assert
        Assert.Contains("Brief", SubagentRow(tab, 0).TextContent);
        Assert.Contains("New helper", SubagentRow(tab, 1).TextContent);
        await fixture.Agents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemovingAnUnchosenSubagentDropsItFromTheDraft()
    {
        // Arrange
        var fixture = new SubagentFixture();
        await using var ui = CreateContext(fixture.History, fixture.Owner, out _, agents: fixture.Agents);
        var tab = Render(ui, fixture.Owner);
        AddBriefSubagent(tab);
        Button(tab.Find("section[aria-label='My agents']"), "Add subagent").Click();
        Assert.Contains("Choose an agent", DraftTree(tab).TextContent);

        // Act
        tab.Find("button[aria-label='Remove subagent 3']").Click();

        // Assert
        Assert.DoesNotContain("Choose an agent", DraftTree(tab).TextContent);
        await fixture.Agents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SavingTheEditedDraftSavesTheOrderedPinsAndTheirSources()
    {
        // Arrange
        var fixture = new SubagentFixture();
        await using var ui = CreateContext(fixture.History, fixture.Owner, out _, agents: fixture.Agents);
        var tab = Render(ui, fixture.Owner);
        AddBriefSubagent(tab);
        tab.Find("button[aria-label='Move subagent 2 up']").Click();
        Button(tab.Find("section[aria-label='My agents']"), "Add subagent").Click();
        tab.Find("button[aria-label='Remove subagent 3']").Click();

        // Act
        Button(tab.Find("section[aria-label='My agents']"), "Save agent").Click();

        // Assert
        await fixture.Agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft =>
            draft.Subagents.Count == 2 && draft.Subagents[0].AgentId == "plugin.brief"
            && draft.Subagents[0].Revision == "v2" && draft.Subagents[0].BuiltInFingerprint == "fingerprint-v2"
            && draft.Subagents[0].FunctionName == "brief" && draft.Subagents[0].Description == "Summarize the selected feed."
            && draft.Subagents[0].Sources["plugin.feed"] == "feed-1"
            && draft.Subagents[1].FunctionName == "helper" && draft.Subagents[1].Revision == "2"), Arg.Any<CancellationToken>());
    }

    private static void OpenPrivateAgent(IRenderedComponent<AgentsTab> tab)
    {
        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
    }

    private static void OpenPrivateAgentEditor(IRenderedComponent<AgentsTab> tab)
    {
        OpenPrivateAgent(tab);
        Button(tab.Find("section[aria-label='My agents']"), "Edit").Click();
    }

    // Updates the helper pin, then adds the Brief built-in reading feed-1 as the second subagent.
    private static void AddBriefSubagent(IRenderedComponent<AgentsTab> tab)
    {
        OpenPrivateAgentEditor(tab);
        Button(SubagentRow(tab, 0), "Update").Click();
        Button(tab.Find("section[aria-label='My agents']"), "Add subagent").Click();
        SubagentRow(tab, 1).QuerySelector("select")!.Change(Option(SubagentRow(tab, 1), "Brief (built-in, version v2)"));
        SubagentRow(tab, 1).QuerySelector("input[maxlength='64']")!.Change("brief");
        SubagentRow(tab, 1).QuerySelector("input[maxlength='512']")!.Change("Summarize the selected feed.");
        SubagentRow(tab, 1).QuerySelectorAll("select")[1].Change("feed-1");
    }

    private static AngleSharp.Dom.IElement SubagentRow(IRenderedComponent<AgentsTab> tab, int index) =>
        tab.FindAll(".private-subagent")[index];

    private static AngleSharp.Dom.IElement DraftTree(IRenderedComponent<AgentsTab> tab) =>
        tab.Find("section[aria-label='Draft agent tree for Weekly review']");

    [Fact]
    public async Task RemovedBuiltInVersionRequiresExplicitReplacementAndKeepsCompatibleSources()
    {
        var fixture = new SubagentFixture(missingBuiltIn: true);
        fixture.Agents.When(agents => agents.SaveAsync(Arg.Is<PrivateAgentDraft>(draft => draft.Subagents[1].FunctionName == "helper"),
            Arg.Any<CancellationToken>())).Do(_ => throw new PrivateAgentException("This function name is already used.") { SubagentIndex = 1 });
        await using var ui = CreateContext(fixture.History, fixture.Owner, out _, agents: fixture.Agents, schedules: fixture.Schedules);
        var tab = Render(ui, fixture.Owner);
        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        var section = () => tab.Find("section[aria-label='My agents']");
        Assert.True(Button(section(), "Run private agent").HasAttribute("disabled"));
        Button(section(), "Edit").Click();

        Assert.Contains("Needs review", Row(1).TextContent);
        Assert.DoesNotContain(Row(1).QuerySelectorAll("button"), button => button.TextContent.Trim() == "Update");
        Row(1).QuerySelector("select")!.Change(Option(Row(1), "Brief (built-in, version v2)"));
        Assert.DoesNotContain("Needs review", Row(1).TextContent);
        Assert.Equal("feed-1", Row(1).QuerySelectorAll("select")[1].GetAttribute("value"));
        Assert.Contains("Another reader (required)", Row(1).TextContent);
        Row(1).QuerySelector("input[maxlength='64']")!.Change("helper");
        Button(section(), "Save agent").Click();

        Assert.Null(Row(0).QuerySelector("[role=alert]"));
        Assert.Contains("This function name is already used.", Row(1).QuerySelector("[role=alert]")!.TextContent);
        Assert.Contains("Draft agent tree", tab.Markup);
        Show(tab, "Schedules");
        var schedules = tab.Find("section[aria-label='Schedules']");
        Button(schedules, "Review and enable").Click();
        Assert.True(Button(schedules, "Enable schedule").HasAttribute("disabled"));
        Assert.True(schedules.QuerySelector(".schedule-enable input[type=checkbox]")!.HasAttribute("disabled"));

        AngleSharp.Dom.IElement Row(int index) => tab.FindAll(".private-subagent")[index];
    }

    [Fact]
    public async Task UpdatingAnInstalledBuiltInPinRetainsItsCompatibleSources()
    {
        var fixture = new SubagentFixture(builtInUpdate: true);
        await using var ui = CreateContext(fixture.History, fixture.Owner, out _, agents: fixture.Agents);
        var tab = Render(ui, fixture.Owner);
        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        var section = () => tab.Find("section[aria-label='My agents']");
        Button(section(), "Edit").Click();
        var row = () => tab.FindAll(".private-subagent")[1];
        Assert.Contains("Version v1", row().TextContent);
        Assert.Contains("Update available", row().TextContent);
        Button(row(), "Update").Click();
        Assert.Contains("Version v2", row().TextContent);
        Assert.DoesNotContain("Update available", row().TextContent);
        Assert.Equal("feed-1", row().QuerySelectorAll("select")[1].GetAttribute("value"));
    }

    [Fact]
    public async Task ReloadKeepsExactUnsavedPinMetadataButReflectsNewRevisionsAndArchive()
    {
        var fixture = new SubagentFixture();
        var helper = new PrivateAgentDraft(Guid.NewGuid(), 1, "Fixture helper", "Help.", []);
        var card = new PrivateAgentCard(helper, false, [])
        {
            ApprovalNodes = [new("root", helper.Title, "1", [new("fixture.tool", "Fixture reader", "Fixture source")])]
        };
        fixture.Agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new PrivateAgentsPage([card], [], null));
        await using var ui = CreateContext(fixture.History, fixture.Owner, out var changes, agents: fixture.Agents);
        var tab = Render(ui, fixture.Owner);
        Show(tab, "My agents");
        var section = () => tab.Find("section[aria-label='My agents']");
        Button(section(), "New agent").Click();
        Button(section(), "Add subagent").Click();
        var row = () => tab.Find(".private-subagent");
        row().QuerySelector("select")!.Change(Option(row(), "Fixture helper (private, revision 1)"));
        Assert.Contains("Fixture reader: Fixture source", tab.Find("[role=tree]").TextContent);

        card = card with { Draft = helper with { Revision = 2, Title = "Renamed helper" }, ApprovalNodes = [] };
        changes.Publish(fixture.Owner, ChangeTopic.AgentDefinitions);
        tab.WaitForAssertion(() => Assert.Contains("Update available", row().TextContent));
        Assert.Contains("Fixture helper", tab.Find("[role=tree]").TextContent);
        Assert.Contains("Fixture reader: Fixture source", tab.Find("[role=tree]").TextContent);

        card = card with { Archived = true };
        changes.Publish(fixture.Owner, ChangeTopic.AgentDefinitions);
        tab.WaitForAssertion(() => Assert.Contains("Needs review", row().TextContent));
        Assert.DoesNotContain(row().QuerySelectorAll("button"), button => button.TextContent.Trim() == "Update");
    }

    [Fact]
    public async Task ApprovalsShowSourcesByAgentAndArchiveShowsTransitiveDependents()
    {
        var fixture = new SubagentFixture();
        await using var ui = CreateContext(fixture.History, fixture.Owner, out _, agents: fixture.Agents, schedules: fixture.Schedules);
        var tab = Render(ui, fixture.Owner);
        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        AssertApprovalGroups();

        tab.FindAll("ul[aria-label='Agent definitions'] button")[1].Click();
        Button(tab.Find("section[aria-label='My agents']"), "Archive").Click();
        Assert.Contains("their schedules will pause", tab.Find("section[aria-label='My agents']").TextContent);
        Assert.Equal(["Weekly review", "Monthly review"], tab.FindAll("ul[aria-label='Affected agents'] li").Select(item => item.TextContent));

        Show(tab, "Schedules");
        Button(tab.Find("section[aria-label='Schedules']"), "Review and enable").Click();
        AssertApprovalGroups();

        void AssertApprovalGroups()
        {
            var groups = tab.Find("ul[aria-label='Agents and sources']").Children;
            Assert.Equal(2, groups.Length);
            Assert.Contains("Weekly review", groups[0].TextContent);
            Assert.Contains("No sources", groups[0].TextContent);
            Assert.Contains("Helper", groups[1].TextContent);
            Assert.Contains("Feed reader: Selected feed", groups[1].TextContent);
        }
    }

    private static string? Option(AngleSharp.Dom.IElement row, string text) =>
        row.QuerySelectorAll("option").Single(option => option.TextContent.Trim() == text).GetAttribute("value");

    private sealed class SubagentFixture
    {
        public Guid Owner { get; } = Guid.NewGuid();
        public IAgentRunHistory History { get; } = Substitute.For<IAgentRunHistory>();
        public IPrivateAgents Agents { get; } = Substitute.For<IPrivateAgents>();
        public IAgentSchedules Schedules { get; } = Substitute.For<IAgentSchedules>();

        public SubagentFixture(bool missingBuiltIn = false, bool builtInUpdate = false)
        {
            History.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
            var helper = new PrivateAgentDraft(Guid.NewGuid(), 2, "New helper", "Help.", []);
            var oldHelper = new AgentSubagentDraft("helper", "Help.", $"private:{helper.Id:N}", "1");
            var builtInPin = new AgentSubagentDraft("brief", "Summarize.", "plugin.brief", "v1")
            {
                BuiltInFingerprint = "fingerprint-v1",
                Sources = new Dictionary<string, string> { ["plugin.feed"] = "feed-1", ["removed.reader"] = "removed-1" }
            };
            var root = new PrivateAgentDraft(Guid.NewGuid(), 1, "Weekly review", "Review the week.", [])
                { Subagents = missingBuiltIn || builtInUpdate ? [oldHelper, builtInPin] : [oldHelper] };
            AgentSubagentState[] pins = missingBuiltIn || builtInUpdate
                ? [new(oldHelper, "Helper", AgentSubagentStatus.UpdateAvailable, []),
                    new(builtInPin, builtInUpdate ? "Brief" : null,
                        builtInUpdate ? AgentSubagentStatus.UpdateAvailable : AgentSubagentStatus.NeedsReview, []) { Unavailable = missingBuiltIn }]
                : [new(oldHelper, "Helper", AgentSubagentStatus.UpdateAvailable, [])];
            AgentApprovalNode[] approval =
                [new("root", root.Title, "1", []), new("root/helper", "Helper", "1", [new("plugin.feed", "Feed reader", "Selected feed")])];
            BuiltInAgentCard current = new("plugin.brief", "v2", "Brief", "Summarize sources.",
                [new("plugin.feed", "Feed reader", "Read feed.", true, [new("feed-1", "Selected feed")]),
                    new("plugin.another", "Another reader", "Read another feed.", true, [])], 2)
                { Fingerprint = "fingerprint-v2" };
            Agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage(
                [new(root, false, []) { Subagents = pins, ApprovalNodes = approval },
                    new(helper, false, []) { ArchiveDependents = ["Weekly review", "Monthly review"] }], [], null)
            {
                BuiltInAgents = builtInUpdate
                    ? [current, current with { Version = "v1", Fingerprint = "fingerprint-v1", UpdateVersion = "v2" }]
                    : [current]
            });
            var key = $"private:{root.Id:N}";
            Schedules.LoadAsync(Arg.Any<CancellationToken>()).Returns(new AgentSchedulesPage(
                [new(new(Guid.NewGuid(), 1, key, "0 9 * * *", "UTC", new Dictionary<string, string>()), root.Title,
                    false, ["Tomorrow"], null, null, null) { ApprovalNodes = approval }],
                [new(key, root.Title, []) { Revision = "1", NeedsReview = missingBuiltIn }], ["UTC"], null));
        }
    }

    [Fact]
    public async Task APrivateAgentCannotRunUntilItsLaunchIsApproved()
    {
        // Arrange
        await using var ui = CreatePrivateLaunchContext(out var owner, out _);
        var tab = Render(ui, owner);
        Show(tab, "My agents");

        // Act
        tab.Find("ul[aria-label='Agent definitions'] button").Click();

        // Assert
        Assert.True(Button(tab.Find("section[aria-label='My agents']"), "Run private agent").HasAttribute("disabled"));
    }

    [Fact]
    public async Task PrivateLaunchSelectsTheNewlyQueuedRunAfterOlderRunsLoad()
    {
        // Arrange
        await using var ui = CreatePrivateLaunchContext(out var owner, out var run);
        var tab = Render(ui, owner);
        OlderRuns(tab).Click();
        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        var section = tab.Find("section[aria-label='My agents']");
        section.QuerySelector("input[type=checkbox]")!.Change(true);

        // Act
        Button(section, "Run private agent").Click();

        // Assert
        AssertView(tab, "Run history");
        Assert.Equal("true", tab.Find($"[data-run-id='{run.Id}']").GetAttribute("aria-current"));
        ui.JSInterop.VerifyFocusAsyncInvoke();
        Assert.Contains("Agent run queued.", tab.Find("#agent-run-detail").TextContent);
    }

    private static BunitContext CreatePrivateLaunchContext(out Guid owner, out AgentRunSummary run)
    {
        owner = Guid.NewGuid();
        run = Run(WorkItemStatus.Queued);
        var definition = new PrivateAgentDraft(Guid.NewGuid(), 2, "Personal summary", "Summarize.", []);
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([run], 50));
        history.ListAsync(50, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        history.ReadAsync(run.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(run, null, null));
        var agents = Substitute.For<IPrivateAgents>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage([new(definition, false, [])], [], null));
        agents.StartAsync(definition.Id!.Value, 2, true, Arg.Any<CancellationToken>()).Returns(run.Id);
        return CreateContext(history, owner, out _, agents: agents);
    }

    [Fact]
    public async Task ReviewProposalsChangeOnlyTheUnsavedDraft()
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var agents = Substitute.For<IPrivateAgents>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage([], [], null));
        var sent = new PrivateAgentDraft(null, null, "Brief", "Summarize.", []);
        var id = Guid.NewGuid();
        agents.ReviewAsync(Arg.Any<PrivateAgentDraft>(), true, Arg.Any<CancellationToken>())
            .Returns(new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Queued)));
        agents.ReadReviewAsync(id, Arg.Any<CancellationToken>()).Returns(new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Queued)),
            new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Completed))
        {
            Proposals =
            [
                new(PrivateAgentReviewField.Title, null, "Say when it runs.", "Brief", "Morning brief"),
                new(PrivateAgentReviewField.Instructions, null, "Bound the result.", "Summarize.", "Summarize in three bullets.")
            ],
            Notes = ["Add a calendar source."]
        });
        await using var ui = CreateContext(history, owner, out var changes, agents: agents);
        var tab = Render(ui, owner);
        var section = () => tab.Find("section[aria-label='My agents']");

        Show(tab, "My agents");
        Button(section(), "New agent").Click();
        section().QuerySelector("input[maxlength='160']")!.Change("Brief");
        section().QuerySelector("textarea")!.Change("Summarize.");
        Assert.True(Button(section(), "Review draft").HasAttribute("disabled"));
        section().QuerySelector(".agent-review input[type=checkbox]")!.Change(true);
        Button(section(), "Review draft").Click();

        await agents.Received(1).ReviewAsync(Arg.Is<PrivateAgentDraft>(draft => draft.Title == "Brief" && draft.Instructions == "Summarize."),
            true, Arg.Any<CancellationToken>());
        Assert.Contains("Review queued…", section().QuerySelector("[data-state='review-progress']")!.TextContent);
        Assert.False(section().QuerySelector(".agent-review input[type=checkbox]")!.HasAttribute("checked"));
        Assert.True(Button(section(), "Review draft").HasAttribute("disabled"));

        changes.Publish(owner, ChangeTopic.Jobs);
        tab.WaitForAssertion(() => Assert.Equal(2, section().QuerySelectorAll(".agent-proposal").Length));
        var instructions = section().QuerySelectorAll(".agent-proposal")[1];
        Assert.Equal("Summarize.", instructions.QuerySelector("del")!.TextContent);
        Assert.Equal("Summarize in three bullets.", instructions.QuerySelector("ins")!.TextContent);
        Assert.Contains("Add a calendar source.", section().QuerySelector("ul[aria-label='Review notes']")!.TextContent);

        Button(section().QuerySelectorAll(".agent-proposal")[0], "Accept").Click();
        Assert.Equal("Morning brief", section().QuerySelector("input[maxlength='160']")!.GetAttribute("value"));
        Assert.Equal("accepted", section().QuerySelectorAll(".agent-proposal")[0].GetAttribute("data-proposal-state"));
        Assert.Null(section().QuerySelector("[data-state='review-outdated']"));
        Button(section().QuerySelectorAll(".agent-proposal")[1], "Dismiss").Click();
        Assert.Equal("dismissed", section().QuerySelectorAll(".agent-proposal")[1].GetAttribute("data-proposal-state"));
        Assert.Equal("Summarize.", section().QuerySelector("textarea")!.GetAttribute("value"));
        await agents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());

        Button(section(), "Save agent").Click();
        await agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft => draft.Title == "Morning brief" && draft.Instructions == "Summarize."),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AReviewStaysWithTheDraftAndIsOutdatedOnceTheDraftChanges()
    {
        // Arrange
        await using var review = new DraftReviewFixture(DraftReviewOutcome.Proposal);
        review.ReviewNewDraft();
        Show(review.Tab, "Schedules");
        Show(review.Tab, "My agents");

        // Act
        review.Section().QuerySelector("textarea")!.Change("Summarize my feed.");

        // Assert
        Assert.NotNull(review.Section().QuerySelector("[data-state='review-outdated']"));
        var proposal = review.Section().QuerySelector(".agent-proposal")!;
        Assert.Equal("changed", proposal.GetAttribute("data-proposal-state"));
        Assert.DoesNotContain(proposal.QuerySelectorAll("button"), button => button.TextContent.Trim() == "Accept");
    }

    [Fact]
    public async Task ARefusedReviewKeepsTheEarlierProposal()
    {
        // Arrange
        await using var review = new DraftReviewFixture(DraftReviewOutcome.Proposal, DraftReviewOutcome.Refused);
        review.ReviewNewDraft();
        review.Section().QuerySelector("textarea")!.Change("Summarize my feed.");

        // Act
        review.RequestReview();

        // Assert
        Assert.Contains("Hosted inference for agent runs is disabled.", review.Tab.Find("[data-state='private-notice']").TextContent);
        Assert.NotNull(review.Section().QuerySelector(".agent-proposal"));
    }

    [Fact]
    public async Task AnEmptyReviewClearsTheEarlierProposal()
    {
        // Arrange
        await using var review = new DraftReviewFixture(DraftReviewOutcome.Proposal, DraftReviewOutcome.Empty);
        review.ReviewNewDraft();
        review.Section().QuerySelector("textarea")!.Change("Summarize my feed.");

        // Act
        review.RequestReview();

        // Assert
        review.Tab.WaitForAssertion(() => Assert.NotNull(review.Section().QuerySelector("[data-state='review-empty']")));
        Assert.Empty(review.Section().QuerySelectorAll(".agent-proposal"));
    }

    [Fact]
    public async Task AFailedReviewLeavesTheDraftUnchanged()
    {
        // Arrange
        await using var review = new DraftReviewFixture(DraftReviewOutcome.Failed);
        review.WriteNewDraft();
        review.RequestReview();
        var inProgress = review.Section().QuerySelector("[data-state='review-progress']");

        // Act
        review.Changes.Publish(review.Owner, ChangeTopic.Jobs);

        // Assert
        Assert.NotNull(inProgress);
        review.Tab.WaitForAssertion(() => Assert.Contains("didn't pass validation. Your draft wasn't changed.",
            review.Section().QuerySelector("[data-state='review-failed']")!.TextContent));
        Assert.Equal("Brief", review.Section().QuerySelector("input[maxlength='160']")!.GetAttribute("value"));
        Assert.Equal("Summarize.", review.Section().QuerySelector("textarea")!.GetAttribute("value"));
    }

    private enum DraftReviewOutcome
    {
        /// <summary>The review completes with one instructions proposal.</summary>
        Proposal,
        /// <summary>The review is refused before it starts.</summary>
        Refused,
        /// <summary>The review completes without proposals.</summary>
        Empty,
        /// <summary>The review starts running, then fails validation on its next read.</summary>
        Failed,
    }

    /// <summary>A new draft whose reviews return the given outcomes, in order.</summary>
    private sealed class DraftReviewFixture : IAsyncDisposable
    {
        private readonly BunitContext _ui;

        public DraftReviewFixture(params DraftReviewOutcome[] outcomes)
        {
            var history = Substitute.For<IAgentRunHistory>();
            history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
            var agents = Substitute.For<IPrivateAgents>();
            agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage([], [], null));
            var sent = new PrivateAgentDraft(null, null, "Brief", "Summarize.", []);
            var reviews = outcomes.Select(outcome => Review(agents, sent, outcome)).ToArray();
            agents.ReviewAsync(Arg.Any<PrivateAgentDraft>(), true, Arg.Any<CancellationToken>()).Returns(reviews[0], reviews[1..]);
            _ui = CreateContext(history, Owner, out var changes, agents: agents);
            Changes = changes;
            Tab = Render(_ui, Owner);
        }

        public Guid Owner { get; } = Guid.NewGuid();

        public FakeOwnerChanges Changes { get; }

        public IRenderedComponent<AgentsTab> Tab { get; }

        public AngleSharp.Dom.IElement Section() => Tab.Find("section[aria-label='My agents']");

        public void WriteNewDraft()
        {
            Show(Tab, "My agents");
            Button(Section(), "New agent").Click();
            Section().QuerySelector("input[maxlength='160']")!.Change("Brief");
            Section().QuerySelector("textarea")!.Change("Summarize.");
        }

        /// <summary>Writes a new draft and waits for its first review's proposal.</summary>
        public void ReviewNewDraft()
        {
            WriteNewDraft();
            RequestReview();
            Tab.WaitForAssertion(() => Assert.Single(Section().QuerySelectorAll(".agent-proposal")));
        }

        public void RequestReview()
        {
            Section().QuerySelector(".agent-review input[type=checkbox]")!.Change(true);
            Button(Section(), "Review draft").Click();
        }

        public ValueTask DisposeAsync() => _ui.DisposeAsync();

        private static Func<NSubstitute.Core.CallInfo, Task<PrivateAgentReview>> Review(IPrivateAgents agents, PrivateAgentDraft sent,
            DraftReviewOutcome outcome)
        {
            var id = Guid.NewGuid();
            switch (outcome)
            {
                case DraftReviewOutcome.Refused:
                    return _ => throw new PrivateAgentException("Hosted inference for agent runs is disabled.");
                case DraftReviewOutcome.Proposal:
                    agents.ReadReviewAsync(id, Arg.Any<CancellationToken>()).Returns(
                        new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Completed))
                        {
                            Proposals = [new(PrivateAgentReviewField.Instructions, null, "Bound the result.", "Summarize.", "Summarize briefly.")]
                        });
                    return _ => Task.FromResult(new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Completed)));
                case DraftReviewOutcome.Empty:
                    agents.ReadReviewAsync(id, Arg.Any<CancellationToken>()).Returns(
                        new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Completed)));
                    return _ => Task.FromResult(new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Completed)));
                default:
                    agents.ReadReviewAsync(id, Arg.Any<CancellationToken>()).Returns(
                        new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Running)),
                        new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Failed)) { Error = "Copilot returned a result that didn't pass validation." });
                    return _ => Task.FromResult(new PrivateAgentReview(id, sent, Progress(id, WorkItemStatus.Running)));
            }
        }
    }

    [Fact]
    public async Task AcceptingASubagentDescriptionKeepsItsPinnedAgent()
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var subagent = new AgentSubagentDraft("mail_triage", "Sorts mail.", "private:0123", "2")
        {
            Sources = new Dictionary<string, string> { ["plugin.feed"] = "feed-1" }
        };
        var saved = new PrivateAgentDraft(Guid.NewGuid(), 3, "Weekly review", "Review my week.", []) { Subagents = [subagent] };
        var agents = Substitute.For<IPrivateAgents>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(new PrivateAgentsPage([new(saved, false, [])], [], null));
        var id = Guid.NewGuid();
        // The reviewed draft is read back from JSON, so its sources are an equal copy rather than the same dictionary.
        var reviewed = saved with { Subagents = [subagent with { Sources = new Dictionary<string, string>(subagent.Sources) }] };
        agents.ReviewAsync(Arg.Any<PrivateAgentDraft>(), true, Arg.Any<CancellationToken>())
            .Returns(new PrivateAgentReview(id, reviewed, Progress(id, WorkItemStatus.Completed)));
        agents.ReadReviewAsync(id, Arg.Any<CancellationToken>()).Returns(new PrivateAgentReview(id, reviewed, Progress(id, WorkItemStatus.Completed))
        {
            Proposals = [new(PrivateAgentReviewField.SubagentDescription, "mail_triage", "Be specific.", "Sorts mail.", "Sorts unread Inbox mail by urgency.")]
        });
        await using var ui = CreateContext(history, owner, out _, agents: agents);
        var tab = Render(ui, owner);
        var section = () => tab.Find("section[aria-label='My agents']");

        Show(tab, "My agents");
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Button(section(), "Edit").Click();
        section().QuerySelector(".agent-review input[type=checkbox]")!.Change(true);
        Button(section(), "Review draft").Click();
        tab.WaitForAssertion(() => Assert.Contains("Description of mail_triage", section().QuerySelector(".agent-proposal h5")!.TextContent));
        Assert.Null(section().QuerySelector("[data-state='review-outdated']"));
        Button(section().QuerySelector(".agent-proposal")!, "Accept").Click();
        Assert.Null(section().QuerySelector("[data-state='review-outdated']"));

        // Reopening the saved agent restores its saved description, so the proposal can be accepted again.
        Button(section(), "Cancel").Click();
        Button(section(), "Edit").Click();
        Assert.Equal("pending", section().QuerySelector(".agent-proposal")!.GetAttribute("data-proposal-state"));
        Button(section().QuerySelector(".agent-proposal")!, "Accept").Click();
        Button(section(), "Save agent").Click();

        await agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft => draft.Subagents.Count == 1
            && draft.Subagents[0].Description == "Sorts unread Inbox mail by urgency." && draft.Subagents[0].AgentId == "private:0123"
            && draft.Subagents[0].Revision == "2" && draft.Subagents[0].Sources["plugin.feed"] == "feed-1"), Arg.Any<CancellationToken>());
    }

    private static WorkItemProgress Progress(Guid id, WorkItemStatus status) =>
        new(id.ToString(), "agents", "Review agent definition", status, 0, status.ToString(), Now, [], [],
            AgentJobKinds.ReviewDefinition);

    [Fact]
    public async Task SchedulesShowUpcomingTimesAndErrors()
    {
        // Arrange
        await using var fixture = new ScheduleFixture();

        // Act
        Show(fixture.Tab, "Schedules");

        // Assert
        Assert.Contains("Mon 2026-12-21 09:00 (UTC-08:00)", fixture.Section().TextContent);
        Assert.Contains("Paused because hosted inference approval changed.", fixture.Section().QuerySelector("[role=alert]")!.TextContent);
    }

    [Fact]
    public async Task ShowingAScheduledRunSelectsItInRunHistory()
    {
        // Arrange
        await using var fixture = new ScheduleFixture();
        Show(fixture.Tab, "Schedules");

        // Act
        fixture.Button("Show run").Click();

        // Assert
        var tab = fixture.Tab;
        await fixture.History.Received(1).ReadAsync(fixture.Current.Id, Arg.Any<CancellationToken>());
        AssertView(tab, "Run history");
        Assert.Equal("true", tab.Find("[data-run-id]").GetAttribute("aria-current"));
        fixture.Context.JSInterop.VerifyFocusAsyncInvoke();
        Assert.DoesNotContain("Agent run queued.", tab.Find("#agent-run-detail").TextContent);
    }

    [Fact]
    public async Task ReviewingAScheduleShowsItsUpcomingTimesAndWaitsForApproval()
    {
        // Arrange
        await using var fixture = new ScheduleFixture();
        Show(fixture.Tab, "Schedules");

        // Act
        fixture.Button("Review and enable").Click();

        // Assert
        Assert.Contains("Tue 2026-12-22 09:00 (UTC-08:00)", fixture.Section().QuerySelector("ul[aria-label='Upcoming times']")!.TextContent);
        Assert.True(fixture.Button("Enable schedule").HasAttribute("disabled"));
        Assert.Null(fixture.Section().QuerySelector(".schedule-enable [data-image-notice]"));
    }

    [Fact]
    public async Task ImageAccessTurnedOnAfterApprovalClearsItAndExplainsWhatIsSent()
    {
        // Arrange
        await using var fixture = new ScheduleFixture();
        fixture.ApproveReview();
        fixture.AgentChoice = fixture.AgentChoice with { ViewsImages = true, Revision = "7" };

        // Act
        fixture.Changes.Publish(fixture.Owner, ChangeTopic.AgentDefinitions);

        // Assert
        fixture.Tab.WaitForAssertion(() => Assert.True(fixture.Button("Enable schedule").HasAttribute("disabled")));
        Assert.Contains("sent to the hosted AI service", fixture.Section().QuerySelector(".schedule-enable [data-image-notice]")!.TextContent);
    }

    [Fact]
    public async Task EnablingAnApprovedScheduleUsesTheApprovedRevision()
    {
        // Arrange
        await using var fixture = new ScheduleFixture();
        fixture.ApproveReview();
        fixture.AgentChoice = fixture.AgentChoice with { ViewsImages = true, Revision = "7" };
        fixture.Changes.Publish(fixture.Owner, ChangeTopic.AgentDefinitions);
        fixture.Tab.WaitForAssertion(() => Assert.True(fixture.Button("Enable schedule").HasAttribute("disabled")));
        fixture.Section().QuerySelector(".schedule-enable input[type=checkbox]")!.Change(true);

        // Act
        fixture.Button("Enable schedule").Click();

        // Assert
        await fixture.Schedules.Received(1).EnableAsync(fixture.Id, 3, true, Arg.Any<CancellationToken>(), "7");
        fixture.Tab.WaitForAssertion(() => Assert.Contains("Pause schedule", fixture.Section().TextContent));
    }

    [Fact]
    public async Task EditingAScheduleMovesFocusToItsForm()
    {
        // Arrange
        await using var fixture = new ScheduleFixture();
        Show(fixture.Tab, "Schedules");

        // Act
        fixture.Button("Edit schedule").Click();

        // Assert
        fixture.Context.JSInterop.VerifyFocusAsyncInvoke();
    }

    [Fact]
    public async Task StartingANewScheduleMovesFocusToItsForm()
    {
        // Arrange
        await using var fixture = new ScheduleFixture();
        Show(fixture.Tab, "Schedules");
        fixture.Button("Edit schedule").Click();
        fixture.Button("Cancel").Click();

        // Act
        fixture.Button("New schedule").Click();

        // Assert
        fixture.Context.JSInterop.VerifyFocusAsyncInvoke(2);
    }

    [Fact]
    public async Task AnUnsavedScheduleDraftSurvivesSwitchingSections()
    {
        // Arrange
        await using var fixture = new ScheduleFixture();
        fixture.StartBadDraft();
        Show(fixture.Tab, "My agents");

        // Act
        Show(fixture.Tab, "Schedules");

        // Assert
        Assert.Equal("bad", fixture.Section().QuerySelector("input[maxlength='120']")!.GetAttribute("value"));
    }

    [Fact]
    public async Task PreviewingAnInvalidScheduleShowsTheErrorWithoutSaving()
    {
        // Arrange
        await using var fixture = new ScheduleFixture();
        fixture.StartBadDraft();

        // Act
        fixture.Button("Preview times").Click();

        // Assert
        fixture.Tab.WaitForAssertion(() => Assert.Contains("Enter five fields.", fixture.Section().TextContent));
        await fixture.Schedules.DidNotReceive().SaveAsync(Arg.Any<AgentScheduleDraft>(), Arg.Any<CancellationToken>());
    }

    private sealed class ScheduleFixture : IAsyncDisposable
    {
        private AgentScheduleCard _card;

        public ScheduleFixture()
        {
            History.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([Current], null));
            History.ReadAsync(Current.Id, Arg.Any<CancellationToken>()).Returns(new AgentRunDetail(Current, null, null));
            var draft = new AgentScheduleDraft(Id, 3, "private:agent", "0 9 * * 1-5", "America/Los_Angeles", new Dictionary<string, string>());
            _card = new AgentScheduleCard(draft, "Morning summary", false, ["Mon 2026-12-21 09:00 (UTC-08:00)", "Tue 2026-12-22 09:00 (UTC-08:00)"],
                "Fri 2026-12-18 09:00 (UTC-08:00)", Current.Id, "Paused because hosted inference approval changed.");
            Schedules.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new AgentSchedulesPage([_card],
                [AgentChoice], ["America/Los_Angeles", "UTC"], null));
            Schedules.EnableAsync(Id, 3, true, Arg.Any<CancellationToken>(), "7").Returns(_ =>
            {
                _card = _card with { Enabled = true, Error = null, Draft = draft with { Revision = 4 } };
                return Task.CompletedTask;
            });
            Schedules.PreviewAsync("bad", "UTC", Arg.Any<CancellationToken>()).Returns(new AgentSchedulePreview([], "Enter five fields."));
            Context = CreateContext(History, Owner, out var changes, schedules: Schedules);
            Changes = changes;
            Tab = Render(Context, Owner);
        }

        public Guid Owner { get; } = Guid.NewGuid();
        public Guid Id { get; } = Guid.NewGuid();
        public AgentRunSummary Current { get; } = Run(WorkItemStatus.Queued);
        public IAgentRunHistory History { get; } = Substitute.For<IAgentRunHistory>();
        public IAgentSchedules Schedules { get; } = Substitute.For<IAgentSchedules>();
        public ScheduleAgentChoice AgentChoice { get; set; } = new("private:agent", "Morning summary", []) { Revision = "6" };
        public FakeOwnerChanges Changes { get; }
        public BunitContext Context { get; }
        public IRenderedComponent<AgentsTab> Tab { get; }

        public AngleSharp.Dom.IElement Section() => Tab.Find("section[aria-label='Schedules']");

        public AngleSharp.Dom.IElement Button(string text) =>
            Section().QuerySelectorAll("button").Single(button => button.TextContent.Trim() == text);

        public void ApproveReview()
        {
            Show(Tab, "Schedules");
            Button("Review and enable").Click();
            Section().QuerySelector(".schedule-enable input[type=checkbox]")!.Change(true);
        }

        public void StartBadDraft()
        {
            Show(Tab, "Schedules");
            Button("New schedule").Click();
            Section().QuerySelector("input[maxlength='120']")!.Change("bad");
        }

        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    private static BunitContext CreateContext(IAgentRunHistory source, Guid owner, out FakeOwnerChanges changes,
        IBuiltInAgents? catalog = null, IPrivateAgents? agents = null, IAgentSchedules? schedules = null)
    {
        var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var tree = ui.JSInterop.SetupModule("./_content/TayOs.Panes/agent-tree.js");
        tree.SetupVoid("connect", _ => true).SetVoidResult();
        tree.SetupVoid("focusActive", _ => true).SetVoidResult();
        changes = new FakeOwnerChanges(owner);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        ui.AddCurrentUser();
        ui.Services.AddSingleton(source);
        if (catalog is null)
        {
            catalog = Substitute.For<IBuiltInAgents>();
            catalog.LoadAsync(Arg.Any<CancellationToken>()).Returns(new BuiltInAgentsPage([], null));
        }
        ui.Services.AddSingleton(catalog);
        if (agents is null)
        {
            agents = Substitute.For<IPrivateAgents>();
            agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            {
                var page = await catalog.LoadAsync(call.Arg<CancellationToken>());
                return new PrivateAgentsPage([], [], page.RunBlocked) { BuiltInAgents = page.Agents };
            });
        }
        ui.Services.AddSingleton(agents);
        if (schedules is null)
        {
            schedules = Substitute.For<IAgentSchedules>();
            schedules.LoadAsync(Arg.Any<CancellationToken>()).Returns(new AgentSchedulesPage([], [], [], null));
        }
        ui.Services.AddSingleton(schedules);
        ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
        ui.Services.AddSingleton(TimeProvider.System);
        return ui;
    }

    private static IRenderedComponent<AgentsTab> Render(BunitContext ui, Guid owner) =>
        ui.Render<AgentsTab>(parameters => parameters
            .Add(tab => tab.Title, "Agents")
            .Add(tab => tab.Context, new([], null, default, default, OwnerId: owner)));

    private static void Show(IRenderedComponent<AgentsTab> tab, string view)
    {
        var primary = tab.Find("[aria-label='Agents sections']");
        Button(primary, view == "Run history" ? "Activity" : view).Click();
    }

    private static void AssertView(IRenderedComponent<AgentsTab> tab, string view)
    {
        var section = view == "Run history" ? "Activity" : view;
        Assert.Equal(section, tab.Find("[aria-label='Agents sections'] [aria-current=page]").TextContent);
    }

    private static void SelectBuiltIn(IRenderedComponent<AgentsTab> tab) =>
        tab.Find("[aria-label='Agent definitions'] .built-in-badge").ParentElement!.Click();

    private static AngleSharp.Dom.IElement Button(AngleSharp.Dom.IElement parent, string text) =>
        parent.QuerySelectorAll("button").Single(button => button.TextContent.Trim() == text);
}
