using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Today;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Services;
using TayOs.Today;
using Xunit;

namespace TayOs.Panes.Tests.Today;

public sealed partial class TodayTabTests
{
    [Fact]
    public async Task NewspaperDefaultsToTheCurrentCuratedEditionAndLinksToThePaperForItsActions()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        var paper = AddPaper(context);
        var baseline = Edition(Now, lead: null);
        paper.Edition = baseline;
        paper.Curation = new(Edition(Now.AddMinutes(-30), Mail("Contract review")) with
        {
            Curation = new(Now.AddMinutes(-30), "A quiet morning before the contract call.", PaperLayout.FrontPage),
        }, new(WorkItemStatus.Completed, "Done", Now.AddMinutes(-30)));

        // Act
        var tab = RenderNewspaper(context);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("A quiet morning before the contract call.", tab.Find(".today-edition__standfirst").TextContent));
        Assert.Equal("Contract review", tab.Find(".page-layout .today-edition__lead h4").TextContent);
        Assert.Contains("Curated by Copilot", tab.Find(".today-edition__dateline").TextContent);
        Assert.Equal(["Morning headline"], tab.FindAll(".today-edition__section li").Select(item => item.TextContent));
        Assert.Equal("Open The Today Paper", tab.Find(".today-edition a[href='today/paper']").TextContent);
        // Curation and scheduling stay on /today/paper, so the block offers no edition actions.
        Assert.Empty(tab.FindAll(".today-edition button"));
        Assert.Single(tab.FindAll("style.newspaper-style"));
        Assert.Equal([OwnerId], paper.EditionReads);
        Assert.Equal([OwnerId], paper.CurationReads);
        Assert.Empty(layouts.Writes);
    }

    [Fact]
    public async Task NewspaperFallsBackToSavedSourcesWhenTheRereadCurationIsFromAnotherDay()
    {
        // Arrange
        var (context, _, changes, _) = EditorContext();
        await using var _ = context;
        var paper = AddPaper(context);
        paper.Edition = Edition(Now, lead: null);
        paper.Curation = new(Edition(Now.AddMinutes(-30), Mail("Contract review")) with
        {
            Curation = new(Now.AddMinutes(-30), "A quiet morning before the contract call.", PaperLayout.FrontPage),
        }, new(WorkItemStatus.Completed, "Done", Now.AddMinutes(-30)));
        var tab = RenderNewspaper(context);
        tab.WaitForElement(".today-edition__standfirst");
        paper.Curation = paper.Curation with { Completed = paper.Curation.Completed! with { PreparedAt = Now.AddDays(-1) } };

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Jobs));

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("From your saved sources", tab.Find(".today-edition__dateline").TextContent));
        Assert.Empty(tab.FindAll(".today-edition__standfirst, .today-edition__lead"));
        Assert.Single(paper.EditionReads);
    }

    [Fact]
    public async Task NewspaperLayoutEditorStartsWithTheEditionBlock()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        AddPaper(context).Edition = Edition(Now, lead: null);
        var tab = RenderNewspaper(context);
        tab.WaitForElement(".today-edition__section");

        // Act
        await Button(tab, "Edit layout").ClickAsync(new());

        // Assert
        Assert.Equal([["today-paper-edition"]], tab.FindAll(".layout-editor__column").Select(column => column.QuerySelectorAll("[data-block]")
            .Select(block => block.GetAttribute("data-block")!).ToArray()).ToArray());
    }

    [Fact]
    public async Task NewspaperSavesItsOwnLayoutWithTodayBlocksAndLeavesTodayUnchanged()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddPaper(context).Edition = Edition(Now, lead: null);
        var tab = RenderNewspaper(context);
        tab.WaitForElement(".today-edition__section");
        var initialSections = tab.FindAll(".today-edition__section").Count;

        await Button(tab, "Edit layout").ClickAsync(new());
        await Button(tab, "Add a column to row 1").ClickAsync(new());
        await tab.Find("#layout-editor-add-0-1").ChangeAsync(new() { Value = "today-now-next" });
        await Button(tab, "Add the chosen block to row 1, column 2").ClickAsync(new());

        // Act
        await Button(tab, "Save layout").ClickAsync(new());

        // Assert
        Assert.Equal(1, initialSections);
        var (page, saved) = Assert.Single(layouts.Writes);
        Assert.Equal("newspaper", page);
        Assert.Equal(new PageLayout([new PageRow([new PageColumn(["today-paper-edition"]), new PageColumn(["today-now-next"])])]), saved);
        Assert.Null(layouts.Today);
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout #today-now-next-heading")));
        Assert.Single(tab.FindAll(".page-layout .today-edition"));
    }

    [Fact]
    public async Task TodayDoesNotReadTheEditionWhenItsLayoutDoesNotPlaceIt()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        var paper = AddPaper(context);
        paper.Edition = Edition(Now, lead: null);

        // Act
        var today = Render(context, OwnerContext());

        // Assert
        today.WaitForAssertion(() => Assert.Single(today.FindAll("#today-now-next-heading")));
        Assert.Empty(paper.EditionReads);
        Assert.Empty(today.FindAll(".today-edition"));
    }

    [Fact]
    public async Task TodayReadsTheEditionOnceWhenItsLayoutStartsPlacingIt()
    {
        // Arrange
        var (context, layouts, changes, _) = EditorContext();
        await using var _ = context;
        var paper = AddPaper(context);
        paper.Edition = Edition(Now, lead: null);
        var today = Render(context, OwnerContext());
        today.WaitForElement("#today-now-next-heading");

        layouts.Today = new([new PageRow([new PageColumn(["today-paper-edition"])])]);

        // Act
        await today.InvokeAsync(() => changes.Publish(OwnerId, IUserPageLayouts.Changed("today")));

        // Assert
        today.WaitForAssertion(() => Assert.Single(today.FindAll(".page-layout .today-edition__section")));
        Assert.Single(paper.EditionReads);
    }

    [Fact]
    public async Task TheEmbeddedPaperKeepsTheDeviceZoneWhenTodayUsesAnOverride()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        var paper = AddPaper(context);
        paper.Edition = Edition(Now, lead: null);
        layouts.Today = new([new PageRow([new PageColumn(["today-paper-edition"])])]);
        var preferences = Substitute.For<IUserDisplayPreferences>();
        preferences.GetAsync(Arg.Any<CancellationToken>()).Returns(
            new DisplayPreferences("sage", TimeZoneInfo.FindSystemTimeZoneById("Pacific/Honolulu")));
        context.Services.AddSingleton(preferences);

        // Act
        var today = Render(context, OwnerContext());

        // Assert
        today.WaitForAssertion(() => Assert.Single(today.FindAll(".page-layout .today-edition")));
        Assert.Contains("Time zone: Pacific/Honolulu", today.Markup);
        Assert.Equal(["UTC"], paper.EditionZones);
    }

    [Fact]
    public async Task AFinishedJobRebuildsTheEditionFromSavedSources()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        var paper = AddPaper(context);
        paper.Edition = Edition(Now, lead: null);
        var running = Job("refresh", NewsJobKinds.RefreshNews, "", WorkItemStatus.Running);
        var tab = context.Render<NewspaperTab>(parameters => parameters.Add(p => p.Title, "Newspaper")
            .Add(p => p.Context, OwnerContext() with { WorkItems = [running] }));
        tab.WaitForElement(".today-edition__section li");
        var originalHeadlines = tab.FindAll(".today-edition__section li").Select(item => item.TextContent).ToArray();

        paper.Edition = Edition(Now, Mail("Fresh from the refresh"));

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, OwnerContext() with { WorkItems = [running with { Status = WorkItemStatus.Completed }] }));

        // Assert
        Assert.Equal(["Morning headline"], originalHeadlines);
        tab.WaitForAssertion(() => Assert.Equal("Fresh from the refresh", tab.Find(".today-edition__lead h4").TextContent));
        Assert.Equal(2, paper.EditionReads.Count);
    }

    [Fact]
    public async Task ACurationRereadDoesNotDiscardARebuildInFlight()
    {
        // Arrange
        var (context, _, changes, _) = EditorContext();
        await using var _ = context;
        var paper = AddPaper(context);
        paper.Edition = Edition(Now, lead: null);
        var running = Job("refresh", NewsJobKinds.RefreshNews, "", WorkItemStatus.Running);
        var tab = context.Render<NewspaperTab>(parameters => parameters.Add(p => p.Title, "Newspaper")
            .Add(p => p.Context, OwnerContext() with { WorkItems = [running] }));
        tab.WaitForElement(".today-edition__section");
        var initialSections = tab.FindAll(".today-edition__section").Count;

        paper.Edition = Edition(Now, Mail("Fresh from the refresh"));
        paper.PendingEdition = new();
        tab.Render(parameters => parameters.Add(p => p.Context, OwnerContext() with { WorkItems = [running with { Status = WorkItemStatus.Completed }] }));
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Jobs));
        tab.WaitForState(() => paper.CurationReads.Count == 3);

        // Act
        paper.PendingEdition.SetResult();

        // Assert
        Assert.Equal(1, initialSections);
        tab.WaitForAssertion(() => Assert.Equal("Fresh from the refresh", tab.Find(".today-edition__lead h4").TextContent));
    }

    [Fact]
    public async Task CompletingAJobDoesNotRebuildAnEditionThatIsntPlaced()
    {
        // Arrange
        var (context, layouts, changes, _) = EditorContext();
        await using var _ = context;
        var paper = AddPaper(context);
        var running = Job("refresh", NewsJobKinds.RefreshNews, "", WorkItemStatus.Running);
        var today = await RenderTodayAfterRemovingTheEdition(context, layouts, changes, paper, running);
        paper.Edition = Edition(Now, Mail("Fresh from the refresh"));

        // Act
        today.Render(parameters => parameters.Add(p => p.Context, OwnerContext() with { WorkItems = [running with { Status = WorkItemStatus.Completed }] }));

        // Assert
        Assert.Empty(today.FindAll(".today-edition"));
        Assert.Single(paper.EditionReads);
    }

    [Fact]
    public async Task AJobThatFinishesWhileTheEditionIsntPlacedRebuildsItWhenPlacedAgain()
    {
        // Arrange
        var (context, layouts, changes, _) = EditorContext();
        await using var _ = context;
        var paper = AddPaper(context);
        var running = Job("refresh", NewsJobKinds.RefreshNews, "", WorkItemStatus.Running);
        var today = await RenderTodayAfterRemovingTheEdition(context, layouts, changes, paper, running);
        paper.Edition = Edition(Now, Mail("Fresh from the refresh"));
        today.Render(parameters => parameters.Add(p => p.Context, OwnerContext() with { WorkItems = [running with { Status = WorkItemStatus.Completed }] }));
        layouts.Today = EditionLayout();

        // Act
        await today.InvokeAsync(() => changes.Publish(OwnerId, IUserPageLayouts.Changed("today")));

        // Assert
        today.WaitForAssertion(() => Assert.Equal("Fresh from the refresh", today.Find(".today-edition__lead h4").TextContent));
        Assert.Equal(2, paper.EditionReads.Count);
    }

    private static PageLayout EditionLayout() => new([new PageRow([new PageColumn(["today-paper-edition"])])]);

    private static async Task<IRenderedComponent<TodayTab>> RenderTodayAfterRemovingTheEdition(
        BunitContext context, FakeLayouts layouts, FakeOwnerChanges changes, FakePaper paper, WorkItemProgress running)
    {
        paper.Edition = Edition(Now, lead: null);
        layouts.Today = EditionLayout();
        var today = Render(context, OwnerContext() with { WorkItems = [running] });
        today.WaitForElement(".page-layout .today-edition__section");
        layouts.Today = new([new PageRow([new PageColumn(["today-sources"])])]);
        await today.InvokeAsync(() => changes.Publish(OwnerId, IUserPageLayouts.Changed("today")));
        today.WaitForState(() => today.FindAll(".today-edition").Count == 0);
        return today;
    }

    [Fact]
    public async Task NewspaperShowsSourceRefreshNotices()
    {
        // Arrange
        var changes = new FakeOwnerChanges(OwnerId);
        var orchestrator = new FakeOrchestrator { Failure = new InvalidOperationException("Disconnected.") };
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox(), orchestrator);
        context.Services.AddSingleton<IOwnerChanges>(changes).AddSingleton<IUserPageLayouts>(new FakeLayouts
        {
            Saved = { ["newspaper"] = new([new PageRow([new PageColumn(["today-sources"])])]) },
        });
        var tab = RenderNewspaper(context);
        var toggle = tab.WaitForElement(".today-sources-toggle");
        var sourceToggles = tab.FindAll(".today-sources-toggle").Count;
        await toggle.ClickAsync(new());

        // Act
        await tab.InvokeAsync(() => tab.Find(".today-refresh").Click());

        // Assert
        Assert.Equal(1, sourceToggles);
        Assert.Equal("Refreshing 1 source. 1 source couldn't be refreshed. Check Accounts, then try again.", tab.Find(".today-notice").TextContent);
    }

    [Fact]
    public async Task AnEmptyEditionSaysWhyAsThePaperDoes()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        AddPaper(context).Edition = TodayPaperEdition.FromSections(Now, TimeZoneInfo.Utc, null,
        [
            new(new("news", "News", 1), new([], [new(PaperSourceState.Missing, "There is no saved News digest.")])),
            new(new("tasks", "Tasks", 2), new([], [PaperSourceNotice.DisabledSection])),
        ], null);

        // Act
        var tab = RenderNewspaper(context);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(["There is no saved News digest."],
            tab.FindAll(".today-edition__notices li").Select(item => item.TextContent)));
    }

    [Fact]
    public async Task AnUnreadableEditionKeepsTheLinkToThePaper()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        AddPaper(context).Failure = new TimeoutException();

        // Act
        var tab = RenderNewspaper(context);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("Today's edition couldn't be loaded. Open The Today Paper to try again.",
            tab.Find(".today-edition [role=status]").TextContent));
        Assert.Single(tab.FindAll(".today-edition a[href='today/paper']"));
    }

    [Fact]
    public async Task ACuratedStoryLeavesTheEditionBlockWhenItsSourcesCacheLimitPasses()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        var clock = new TimerCountingClock(Now);
        context.Services.AddSingleton<TimeProvider>(clock);
        var paper = AddPaper(context);
        paper.Clock = clock;
        paper.Edition = Edition(Now, lead: null);
        paper.Curation = new(Edition(Now.AddMinutes(-30), Mail("Contract review") with { ExpiresAt = Now.AddHours(1) }),
            new(WorkItemStatus.Completed, "Done", Now.AddMinutes(-30)));
        var tab = RenderNewspaper(context);
        tab.WaitForState(() => tab.Find(".today-edition__lead h4").TextContent == "Contract review");

        // Act
        clock.Advance(TimeSpan.FromHours(1));

        // Assert
        tab.WaitForAssertion(() => Assert.Empty(tab.FindAll(".today-edition__lead")));
        Assert.Equal(["Morning headline"], tab.FindAll(".today-edition__section li").Select(item => item.TextContent));
        Assert.Single(paper.EditionReads);
    }

    [Fact]
    public async Task AnEditionWithNothingThatExpiresIsNotRereadAsTimePasses()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        var clock = new TimerCountingClock(Now);
        context.Services.AddSingleton<TimeProvider>(clock);
        var paper = AddPaper(context);
        paper.Clock = clock;
        paper.Edition = Edition(Now, lead: null);
        paper.Curation = new(Edition(Now.AddMinutes(-30), Mail("Contract review")),
            new(WorkItemStatus.Completed, "Done", Now.AddMinutes(-30)));
        var tab = RenderNewspaper(context);
        tab.WaitForElement(".today-edition__lead");

        // Act
        clock.Advance(TimeSpan.FromHours(12));

        // Assert
        Assert.Equal(0, clock.ActiveTimers);
        Assert.Single(paper.CurationReads);
        Assert.Single(tab.FindAll(".today-edition__lead"));
    }

    [Fact]
    public async Task DisposingTheEditionBlockReleasesItsExpiryTimer()
    {
        // Arrange
        var (context, _, _, _) = EditorContext();
        await using var _ = context;
        var clock = new TimerCountingClock(Now);
        context.Services.AddSingleton<TimeProvider>(clock);
        var paper = AddPaper(context);
        paper.Clock = clock;
        paper.Edition = Edition(Now, lead: null);
        paper.Curation = new(Edition(Now.AddMinutes(-30), Mail("Contract review") with { ExpiresAt = Now.AddHours(1) }),
            new(WorkItemStatus.Completed, "Done", Now.AddMinutes(-30)));
        var tab = RenderNewspaper(context);
        tab.WaitForState(() => clock.ActiveTimers == 1);

        // Act
        await context.DisposeComponentsAsync();

        // Assert
        Assert.Equal(0, clock.ActiveTimers);
    }

    private static FakePaper AddPaper(BunitContext context)
    {
        var paper = new FakePaper();
        context.Services.AddSingleton<ITodayPaperSource>(paper).AddSingleton<ITodayPaperCurations>(paper);
        return paper;
    }

    private static IRenderedComponent<NewspaperTab> RenderNewspaper(BunitContext context) =>
        context.Render<NewspaperTab>(parameters => parameters.Add(p => p.Title, "Newspaper").Add(p => p.Context, OwnerContext()));

    private static PaperCorrespondence Mail(string subject) =>
        new(new("gmail-1", "Alice Gmail", subject, 1, "Sam Rivera", subject, Now.AddHours(-1), null), "Sign by noon.");

    private static TodayPaperEdition Edition(DateTimeOffset prepared, PaperStory? lead)
    {
        PaperStory[] mail = lead is null ? [] : [lead];
        return TodayPaperEdition.FromSections(prepared, TimeZoneInfo.Utc, null,
        [
            new(new("mail", "Mail", 1, PaperSectionPresentation.Correspondence), new(mail, [])),
            new(new("news", "News", 2), new([new PaperArticle("Morning headline", "Details.")], [])),
        ], lead);
    }

    private sealed class FakePaper : ITodayPaperSource, ITodayPaperCurations
    {
        public TodayPaperEdition? Edition { get; set; }
        public TodayPaperCurationState Curation { get; set; } = new(null, null);
        public Exception? Failure { get; set; }
        public List<Guid> EditionReads { get; } = [];
        public List<string> EditionZones { get; } = [];
        public List<Guid> CurationReads { get; } = [];
        public TaskCompletionSource? PendingEdition { get; set; }
        /// <summary>When set, curation reads hide stories past their expiry, as the saved-edition reader does.</summary>
        public TimeProvider? Clock { get; set; }

        public async Task<TodayPaperEdition> ReadAsync(ITayOsUser user, TimeZoneInfo zone, string? zoneNotice, CancellationToken ct)
        {
            EditionReads.Add(user.Id);
            EditionZones.Add(zone.Id);
            if (PendingEdition is { } pending)
                await pending.Task;
            return Failure is { } failure ? throw failure : Edition!;
        }

        public Task<TodayPaperCurationState> ReadAsync(ITayOsUser user, CancellationToken ct)
        {
            CurationReads.Add(user.Id);
            if (Clock is not { } clock || Curation.Completed is not { } edition)
                return Task.FromResult(Curation);
            var now = clock.GetUtcNow();
            bool Current(PaperStory? story) => story?.ExpiresAt is not { } expires || expires > now;
            return Task.FromResult(Curation with
            {
                Completed = edition with
                {
                    Sections = edition.Sections.Select(section => section with
                    {
                        Content = section.Content with { Items = section.Content.Items.Where(Current).ToArray() }
                    }).ToArray(),
                    Lead = Current(edition.Lead) ? edition.Lead : null
                }
            });
        }

        public Task QueueAsync(ITayOsUser user, TimeZoneInfo zone, CancellationToken ct) =>
            throw new InvalidOperationException("The edition block is read-only.");

        public Task QueueDailyAsync(ITayOsUser user, TimeZoneInfo zone, DateOnly editionDate, CancellationToken ct) =>
            throw new InvalidOperationException("The edition block is read-only.");
    }

    /// <summary>A fake clock that counts its timers that haven't been disposed.</summary>
    private sealed class TimerCountingClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int _active;

        public int ActiveTimers => Volatile.Read(ref _active);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _active);
            return new Counted(base.CreateTimer(callback, state, dueTime, period), this);
        }

        private sealed class Counted(ITimer inner, TimerCountingClock clock) : ITimer
        {
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Decrement(ref clock._active);
                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
