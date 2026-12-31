using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Today;
using TayOs.Models;
using TayOs.Pages;
using TayOs.Panes.Tests.Mail;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Today;

[Trait("Category", "Unit")]
public sealed partial class TodayTabTests
{
    private const string ModulePath = "./_content/TayOs.Panes/today.js";
    private static readonly Guid OwnerId = Guid.NewGuid();
    // Monday 8:00 UTC, before working hours.
    private static readonly DateTimeOffset Now = new(2026, 3, 9, 8, 0, 0, TimeSpan.Zero);
    private static readonly PaneInboxMailbox Gmail = new("gmail-1", "Alice Gmail", "Gmail", Now.AddMinutes(-5), null, false, false);
    private static readonly TodayPaneFeatures BothSources = new(Mail: true, Calendar: true);

    [Theory]
    [InlineData(true, true, "Synced 10 min ago")]
    [InlineData(true, false, "Synced 5 min ago")]
    [InlineData(false, true, "Synced 10 min ago")]
    [InlineData(false, false, null)]
    public async Task TodayShowsOnlyEnabledSources(bool mail, bool calendar, string? freshness)
    {
        // Arrange
        var features = new TodayPaneFeatures(mail, calendar);
        var orchestrator = new FakeOrchestrator();
        var calendars = new FakeCalendars(Account(("work", "Work", [])));
        var inbox = new FakeInbox(new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 0, [])));
        await using var context = CreateContext(calendars, inbox, orchestrator, features: features);
        if (mail)
        {
            context.Services.AddSingleton<IInboxBriefingInputs>(new FakeBriefing());
            context.Services.AddPaneView<MailPaneView>();
        }
        // Act
        var tab = Render(context);

        // Assert
        Assert.Empty(tab.FindAll("[role=toolbar] a[href='today/paper']"));
        Assert.Empty(tab.FindAll("[role=toolbar] .today-sources-toggle, .today-refresh"));
        Assert.Equal(calendar ? 1 : 0, tab.FindAll(".page-layout.page-style-grid #today-now-next-heading").Count);
        Assert.Equal(calendar ? 1 : 0, tab.FindAll(".page-layout #today-agenda-heading").Count);
        Assert.Equal(mail ? 1 : 0, tab.FindAll(".page-layout #today-needs-you-heading").Count);
        Assert.Equal(mail, tab.FindAll("#inbox-digest-title").Count > 0);
        Assert.Equal(mail && calendar, tab.FindAll("a[href='#today-needs-you-heading']").Count > 0);
        Assert.Equal(calendar, tab.FindAll(".now-next__links button").Any(button => button.TextContent == "Open Calendar"));
        Assert.Equal(calendar ? 1 : 0, calendars.Reads.Count);
        Assert.Equal(mail ? 1 : 0, inbox.Reads.Count);

        if (features.HasSources)
        {
            Assert.Contains(freshness!, tab.Find(".page-layout .today-sources-toggle").TextContent);
            Assert.Empty(tab.FindAll("[data-state=today-empty]"));
        }
        else
        {
            Assert.Empty(tab.FindAll(".today-sources-toggle, .today-refresh, #today-sources"));
            Assert.Equal("No jobs need attention and there are no recommendations.", tab.Find("[data-state=today-empty]").TextContent.Trim());
        }

        Assert.Empty(orchestrator.Requests);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OpeningSourcesShowsTheEnabledSectionsAndAppropriateRefreshControl(bool mail, bool calendar)
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox(), features: new(mail, calendar));
        var tab = Render(context);

        // Act
        await ToggleSources(tab);

        // Assert
        Assert.Equal(calendar, tab.FindAll("#today-calendars-heading").Count > 0);
        Assert.Equal(mail, tab.FindAll("#today-inbox-heading").Count > 0);
        Assert.Equal(mail && calendar, tab.FindAll("#today-sources .today-refresh").Count > 0);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RefreshQueuesOnlyEnabledSources(bool mail, bool calendar)
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox(), orchestrator, features: new(mail, calendar));
        var tab = Render(context);
        await ToggleSources(tab);
        var refresh = mail && calendar ? tab.Find("#today-sources .today-refresh")
            : Button(tab, calendar ? "Refresh calendars for Alice Outlook" : "Refresh Inbox for Alice Gmail");

        // Act
        await refresh.ClickAsync(new());

        // Assert
        List<JobKind> expected = [];
        if (calendar) expected.Add(CalendarJobKinds.SyncCalendar);
        if (mail) expected.Add(MailJobKinds.SyncInbox);
        Assert.Equal(expected, orchestrator.Requests.Select(queued => queued.Request.Kind));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedRefreshStopsNeedingAttentionOnlyAfterALaterRunSucceeds(bool laterSuccess)
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        var failed = Job("failed", default, "", WorkItemStatus.Failed) with
        {
            Title = "Refresh weather for saved places", Source = "Weather", ReplaySafe = true, UpdatedAt = Now.AddMinutes(-5),
            RepeatScope = "RefreshWeather",
        };
        // Jobs that share labels but each do their own work, such as agent runs, aren't superseded.
        var once = Job("once", default, "", WorkItemStatus.Failed) with
        {
            Title = "Run agent", ReplaySafe = true, UpdatedAt = Now.AddMinutes(-5),
        };
        var otherScope = failed with { Id = "other", RepeatScope = "SyncInbox/work" };
        var paneContext = new PaneViewContext([], null, default, default);
        const string attention = "section[aria-labelledby=today-job-attention-heading] li strong";
        var tab = Render(context, paneContext with { WorkItems = [failed, once, otherScope] });
        var succeeded = failed with { Id = "succeeded", Status = WorkItemStatus.Completed, UpdatedAt = Now };
        var onceAgain = once with { Id = "once-again", Status = WorkItemStatus.Completed, UpdatedAt = Now };
        WorkItemProgress[] jobs = laterSuccess ? [failed, once, otherScope, succeeded, onceAgain] : [failed, once, otherScope];

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context,
            paneContext with { WorkItems = jobs }));

        // Assert
        // Only the repeatable job in the same scope is superseded.
        if (laterSuccess)
            Assert.Equal(["Run agent", "Refresh weather for saved places"], tab.FindAll(attention).Select(title => title.TextContent));
        else
            Assert.Equal(3, tab.FindAll(attention).Count);
    }

    [Fact]
    public async Task JobCardsUpdateFromJobProgressEvenWithoutSources()
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        var failed = Job("failed", default, "", WorkItemStatus.Failed) with
        {
            Title = "Build daily brief",
            Source = "Agent runs",
            Message = "The run exceeded its deadline.",
            ReplaySafe = true,
        };
        var reconnect = Job("reconnect", default, "", WorkItemStatus.Reconnect) with { Title = "Sync status" };
        var done = Job("done", default, "", WorkItemStatus.Completed) with
        {
            Title = "Review the inbox",
            Recommendations = [new("rec", "Reply", "Confirm the date."), new("rec2", "Archive", "")],
        };
        var running = Job("running", default, "", WorkItemStatus.Running) with
        {
            Title = "Review the calendar",
            Recommendations = [new("rec", "Reschedule", "Move the overlap."), new("rec3", "Decline", "Not needed.")],
        };
        var paneContext = new PaneViewContext([], null, default, default);
        var tab = Render(context, paneContext);

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, paneContext with { WorkItems = [failed, reconnect, done, running] }));

        // Assert
        Assert.Empty(tab.FindAll("[data-state=today-empty], .summary-card, [role=meter]"));
        Assert.Equal(["today-job-attention-heading", "today-recommendations-heading"],
            tab.FindAll(".page-layout h3").Select(heading => heading.Id));
        const string attention = "section[aria-labelledby=today-job-attention-heading]";
        const string recommendations = "section[aria-labelledby=today-recommendations-heading]";
        Assert.Equal(["Build daily brief", "Sync status"], tab.FindAll($"{attention} li strong").Select(title => title.TextContent));
        Assert.Equal(["Failed", "Reconnect"], tab.FindAll($"{attention} .status-chip").Select(chip => chip.TextContent));
        Assert.Contains("Agent runs · The run exceeded its deadline.", tab.Find(attention).TextContent);
        Assert.Equal(["Reply", "Archive", "Reschedule", "Decline"], tab.FindAll($"{recommendations} li strong").Select(title => title.TextContent));
        Assert.Equal(["Confirm the date.", "Move the overlap.", "Not needed."], tab.FindAll($"{recommendations} .control-list__text").Select(description => description.TextContent));
        Assert.Equal(["From Review the inbox", "From Review the inbox", "From Review the calendar", "From Review the calendar"],
            tab.FindAll($"{recommendations} .control-list__source").Select(source => source.TextContent));

    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task JobCardsDisappearWhenTheirLastJobIsRemoved(bool attention, bool recommendations)
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        var failed = Job("failed", default, "", WorkItemStatus.Failed);
        var done = Job("done", default, "", WorkItemStatus.Completed) with
        {
            Recommendations = [new("rec", "Reply", "Confirm the date.")],
        };
        var paneContext = new PaneViewContext([failed, done], null, default, default);
        var tab = Render(context, paneContext);
        WorkItemProgress[] remaining = attention ? [failed] : recommendations ? [done] : [];

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, paneContext with { WorkItems = remaining }));

        // Assert
        Assert.Equal(attention ? 1 : 0, tab.FindAll("#today-job-attention-heading").Count);
        Assert.Equal(recommendations ? 1 : 0, tab.FindAll("#today-recommendations-heading").Count);
        Assert.Equal(attention || recommendations ? 0 : 1, tab.FindAll("[data-state=today-empty]").Count);
        if (!attention && !recommendations)
            Assert.Empty(tab.FindAll(".control-list"));
    }

    [Fact]
    public async Task RetryingAnAttentionJobPassesTheSelectedJobToTheCallback()
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        var failed = Job("failed", default, "", WorkItemStatus.Failed) with { ReplaySafe = true };
        WorkItemProgress? retried = null;
        var tab = Render(context, new PaneViewContext([failed], null, default,
            EventCallback.Factory.Create<WorkItemProgress>(this, job => retried = job)));

        // Act
        await Button(tab, "Retry").ClickAsync(new());

        // Assert
        Assert.Same(failed, retried);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AttentionJobOpensWhereItsOwnerShowsItAndOtherJobsOpenInQueue(bool openRun)
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        PaneDestination? destination = null;
        context.RenderTree.Add<CascadingValue<PaneNavigation>>(p => p.Add(c => c.Value,
            new(new("today"), EventCallback.Factory.Create<PaneDestination>(this, value => destination = value))));
        var run = Job("run-1", default, "", WorkItemStatus.Failed) with
        {
            Title = "Build daily brief", ReplaySafe = true, View = new("View run", "Agents", "owner-pane", "runs", "run-1"),
        };
        var sync = Job("sync-1", default, "", WorkItemStatus.Reconnect) with { Title = "Sync status" };
        var tab = Render(context, new PaneViewContext([run, sync], null, default, default));
        var action = openRun ? "View run Build daily brief in Agents" : "View Sync status in Queue";

        // Act
        await tab.InvokeAsync(() => Button(tab, action).Click());

        // Assert
        const string attention = "section[aria-labelledby=today-job-attention-heading]";
        Assert.Equal(["View run", "Retry", "View job"], tab.FindAll($"{attention} li button").Select(button => button.TextContent.Trim()));
        Assert.Equal(openRun ? new PaneDestination("owner-pane", "runs", ItemId: "run-1") : PaneDestination.WorkstreamJob("sync-1"), destination);
    }

    [Fact]
    public async Task OwnerWithoutSourcesSeesOneClearNextStepInsteadOfEmptySections()
    {
        // Arrange
        var (context, _, _, _, _) = SetupContext(accounts: false);
        await using var _ = context;
        var briefing = Substitute.For<IInboxBriefingInputs>();
        briefing.MailboxesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<PaneInboxMailbox>>([]));
        context.Services.AddSingleton(briefing);
        context.Services.AddPaneView<MailPaneView>();

        // Act
        var tab = Render(context, OwnerContext());

        // Assert
        var setup = tab.Find("section[aria-labelledby=today-setup-heading]");
        Assert.Equal("Get started", setup.QuerySelector("h3")!.TextContent);
        Assert.Equal([("Connect an account", "./connections/accounts/add?returnTo=", "primary"), ("Add a weather place", "./connections/weather/add", "secondary"),
                ("Follow a feed", "./connections/news/add", "secondary")],
            setup.QuerySelectorAll("a").Select(link => (link.TextContent, link.GetAttribute("href"), link.GetAttribute("data-action"))));
        Assert.Empty(tab.FindAll("a[href='today/paper'], .today-sources-toggle, .now-next__links, .today-add-sources, "
            + "#today-now-next-heading, #today-needs-you-heading, #today-agenda-heading, #today-week-heading, #inbox-digest-title, "
            + "[data-state=today-empty], .page-layout__column:not(:empty)"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWeatherSourceChangeUpdatesTheWelcomeAndPaperLink(bool addSource)
    {
        // Arrange
        var (context, changes, user, _, _) = SetupContext(accounts: false);
        await using var _ = context;
        if (!addSource)
            user.Features.Set(new WeatherSource());
        var tab = Render(context, OwnerContext());
        tab.WaitForElement(addSource ? "#today-setup-heading" : ".today-add-sources");
        user.Features.Set<WeatherSource>(addSource ? new() : null);

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, WeatherSetupTopic));

        // Assert
        if (addSource)
        {
            tab.WaitForAssertion(() => Assert.Empty(tab.FindAll("#today-setup-heading")));
            Assert.Equal(["Connect an account", "Add a weather place", "Follow a feed"],
                tab.FindAll(".today-add-sources a").Select(link => link.TextContent));
            Assert.Equal("Add sources", tab.Find(".today-add-sources summary").TextContent);
            Assert.Single(tab.FindAll("[role=toolbar] a[href='today/paper']"));
        }
        else
        {
            tab.WaitForAssertion(() => Assert.Single(tab.FindAll("#today-setup-heading")));
            Assert.Empty(tab.FindAll("a[href='today/paper']"));
        }
    }

    [Fact]
    public async Task WithoutAccountProvidersTheFirstAvailableSetupChoiceLeads()
    {
        // Arrange
        var (context, _, _, _, _) = SetupContext(accounts: false, provider: false);
        await using var _ = context;

        // Act
        var tab = Render(context, OwnerContext());

        // Assert
        Assert.Equal([("Add a weather place", "primary"), ("Follow a feed", "secondary")],
            tab.FindAll("#today-setup-heading ~ * a, .today-setup a").Select(link => (link.TextContent, link.GetAttribute("data-action"))));
    }

    [Fact]
    public async Task SettingsStaysReachableWhenNoSourceCanBeSetUp()
    {
        // Arrange
        await using var nothing = CreateContext(cascadeUser: false);
        var changes = new FakeOwnerChanges(OwnerId);
        nothing.Services.AddSingleton<IOwnerChanges>(changes)
            .AddCascadingValue<ITayOsUser>(services => new FakeFeatureUser(changes).AddPaneFeatures(services))
            .AddSingleton<ISettingsSection>(new FakeSetupSection<AccountSource>("accounts", null))
            .AddPaneView<TayOs.Components.Panes.Settings.ConnectionsPaneView>();
        // Act
        var empty = Render(nothing, OwnerContext());

        // Assert
        Assert.Contains("No sources can be set up", empty.Find("[data-state=today-setup-unavailable]").TextContent);
        Assert.Equal("./connections", empty.Find(".today-setup a").GetAttribute("href"));
        Assert.Empty(empty.FindAll("a[href='today/paper'], .today-add-sources"));
    }

    [Fact]
    public async Task AnUnreadableSetupSourceDoesNotShowTheWelcome()
    {
        // Arrange
        var (context, _, _, weather, _) = SetupContext(accounts: false);
        await using var _ = context;
        weather.Failure = new TimeoutException();

        // Act
        var tab = Render(context, OwnerContext());

        // Assert
        Assert.Empty(tab.FindAll("#today-setup-heading, a[href='today/paper']"));
        Assert.Equal(3, tab.FindAll(".today-add-sources a").Count);
    }

    [Fact]
    public async Task MailOnlyOwnerSeesMailWithoutCalendarPlaceholdersOrOrphanJumps()
    {
        // Arrange
        var (context, _, _, _, _) = SetupContext(accounts: true, inbox: WithMailbox());
        await using var _ = context;

        // Act
        var tab = Render(context, OwnerContext());

        // Assert
        Assert.Equal(["today-needs-you-heading"], tab.FindAll(".page-layout h3[id]").Select(heading => heading.Id));
        Assert.Empty(tab.FindAll(".now-next__links, #today-setup-heading, #today-agenda-heading, #today-week-heading"));
        Assert.Single(tab.FindAll("a[href='today/paper']"));
    }

    [Fact]
    public async Task MissingAccessLinksTargetTheAffectedAccounts()
    {
        // Arrange
        await using var context = CreateContextWithMissingAccess(new FakeOrchestrator());

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("./connections/accounts/mail-only?accounts=change&account=mail-only&addAccess=calendar.read",
            tab.FindAll("a").Single(link => link.TextContent == "Add read calendar access").GetAttribute("href"));
        Assert.Equal("./connections/accounts/gmail-1?accounts=change&account=gmail-1&addAccess=mail.read",
            tab.FindAll("a").Single(link => link.TextContent == "Add read mail access").GetAttribute("href"));
    }

    [Fact]
    public async Task SourcesOfferNoRefreshWhenTheOwnerLacksReadAccess()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContextWithMissingAccess(orchestrator);
        var tab = Render(context);

        // Act
        await ToggleSources(tab);

        // Assert
        Assert.Empty(tab.FindAll("#today-sources .today-refresh, #today-sources .pane-refresh"));
        Assert.Empty(orchestrator.Requests);
    }

    private static BunitContext CreateContextWithMissingAccess(FakeOrchestrator orchestrator)
    {
        var calendars = new FakeCalendars([])
        {
            MissingRead = [new("mail-only", "Mail only", CalendarAccountAccess.Read, "Read calendar")]
        };
        var inbox = new FakeInbox(new PaneInboxToday([Gmail with { CanReadMail = false }], new(PaneInboxGroup.NeedsYou, 0, [])));
        return CreateContext(calendars, inbox, orchestrator);
    }

    [Fact]
    public async Task UnreadableMailboxesWithoutSavedMessagesOnlyAppearInRecovery()
    {
        // Arrange
        var inbox = new FakeInbox(new PaneInboxToday([Gmail with { CanReadMail = false }], new(PaneInboxGroup.NeedsYou, 0, [])));
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), inbox);
        // Act
        var tab = Render(context);

        // Assert
        Assert.Single(tab.FindAll("#today-now-next-heading"));
        Assert.Empty(tab.FindAll("#today-needs-you-heading, a[href='#today-needs-you-heading']"));
        Assert.Equal("Add read mail access", tab.Find("[data-state=today-recovery] a").TextContent);
    }

    [Fact]
    public async Task TodayUsesTheProfileZoneForTheLocalDateAndAgenda()
    {
        // Arrange
        var calendars = new FakeCalendars(Account(("work", "Work", [Event("Late call", 7, 7.5)])));
        var preferences = Substitute.For<IUserDisplayPreferences>();
        preferences.GetAsync(Arg.Any<CancellationToken>()).Returns(
            new DisplayPreferences("sage", TimeZoneInfo.FindSystemTimeZoneById("Pacific/Honolulu")));
        await using var context = CreateContext(calendars);
        context.Services.AddSingleton(preferences);

        // Act
        var tab = Render(context);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("Sun, Mar 8", tab.Shell().Badge));
        Assert.Contains("Time zone: Pacific/Honolulu", tab.Markup);
        Assert.Contains("Late call", tab.Find(".page-layout .agenda-day").TextContent);
    }

    [Fact]
    public async Task ACustomPageUsingTheTodayTemplateKeepsTheDeviceTimeZone()
    {
        // Arrange
        var (context, layouts, _, _) = EditorContext();
        await using var _ = context;
        AddPages(context, new CustomPage("t2", "Work day", "star", "grid", 0, false, PageLayout.Empty) { TemplateId = "today" });
        layouts.Saved["t2"] = NowNext;
        context.Services.AddCascadingValue(_ => new PaneNavigation(CustomPagePaneView.Destination("t2"), default));
        var preferences = Substitute.For<IUserDisplayPreferences>();
        preferences.GetAsync(Arg.Any<CancellationToken>()).Returns(
            new DisplayPreferences("sage", TimeZoneInfo.FindSystemTimeZoneById("Pacific/Honolulu")));
        context.Services.AddSingleton(preferences);

        // Act
        var tab = Render(context, OwnerContext());

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("Mon, Mar 9", tab.Shell().Badge));
        Assert.Contains("Time zone: UTC", tab.Markup);
    }

    [Fact]
    public async Task AgendaShowsOwnedEventsConflictsAndFreeTimeInTheDeviceTimeZone()
    {
        // Arrange
        var calendars = AgendaCalendars();
        await using var context = CreateContext(calendars);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Single(calendars.Reads);
        Assert.Single(context.JSInterop.Invocations, invocation =>
            invocation.Identifier == "import" && Equals(invocation.Arguments[0], ModulePath));
        Assert.Contains("Time zone: UTC", tab.Markup);
        Assert.Contains("Standup", tab.Markup);
        Assert.DoesNotContain("Dentist", tab.Find(".agenda-day").TextContent);
        Assert.Contains("Standup · in 2 h", tab.Find(".now-next").TextContent);
        Assert.Contains("Overlaps Design review", tab.Find(".now-next").TextContent);
        Assert.Contains(Now.AddHours(1).ToString("t"), tab.Find(".now-next").TextContent);
        Assert.Equal("Mon, Mar 9", tab.Shell().Badge);
        var today = tab.Find(".page-layout .agenda-day");
        Assert.Contains("Early call", today.QuerySelector(".agenda-event[data-past]")!.TextContent);
        Assert.Contains("Now", today.QuerySelector(".agenda-now")!.TextContent);
        Assert.Equal(2, today.QuerySelector(".agenda-overlap")!.QuerySelectorAll(".agenda-event").Length);
        Assert.Contains("Free", today.QuerySelector(".agenda-free")!.TextContent);
    }

    [Fact]
    public async Task ExpandingTheAgendaShowsTheRestOfTodaysEvents()
    {
        // Arrange
        await using var context = CreateContext(AgendaCalendars());
        var tab = Render(context);

        // Act
        await tab.Find(".agenda-day .pane-card-list__toggle").ClickAsync(new());

        // Assert
        Assert.Contains("Dentist", tab.Find(".agenda-day").TextContent);
    }

    private static FakeCalendars AgendaCalendars() => new(Account(
        ("work", "Work", [Event("Early call", 7, 7.5), Event("Standup", 10, 11), Event("Design review", 10.5, 11.5)]),
        ("home", "Home", [Event("Dentist", 14, 15)])));

    [Fact]
    public async Task AfterTodaysLastEventNowNextDoesNotPromoteALaterDay()
    {
        // Arrange
        await using var context = CreateContext(AfterLastEventCalendars());

        // Act
        var tab = Render(context);

        // Assert
        var card = tab.Find(".today-highlights");
        Assert.Equal("No more events today.", card.QuerySelector("[data-state=no-events]")!.TextContent);
        Assert.Contains(Now.AddHours(1).ToString("t"), card.QuerySelector(".now-next")!.TextContent);
        Assert.Contains("Early call", tab.Find(".page-layout .agenda-day").TextContent);
        Assert.DoesNotContain("Tomorrow planning", tab.Markup);
        Assert.Single(tab.FindAll(".agenda-day"));
    }

    [Fact]
    public async Task NowNextCanOpenCalendarAfterTodaysLastEvent()
    {
        // Arrange
        await using var context = CreateContext(AfterLastEventCalendars());
        PaneDestination? destination = null;
        context.RenderTree.Add<CascadingValue<PaneNavigation>>(p => p.Add(c => c.Value,
            new(new("today"), EventCallback.Factory.Create<PaneDestination>(this, value => destination = value))));
        var tab = Render(context);
        var open = tab.FindAll(".today-highlights .now-next__links button").Single(button => button.TextContent == "Open Calendar");

        // Act
        await open.ClickAsync(new());

        // Assert
        Assert.Equal("calendar", destination?.PaneId);
    }

    private static FakeCalendars AfterLastEventCalendars() =>
        new(Account(("work", "Work", [Event("Early call", 6, 7), Event("Tomorrow planning", 32, 33)])));

    [Fact]
    public async Task RendersTodayItemsRegisteredByEveryPaneInRegistrationOrder()
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox());
        context.Services.AddPaneView<ContributingPane>().AddPaneView<SecondContributor>();

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal(["today-now-next-heading", "today-needs-you-heading", "today-agenda-heading"],
            tab.FindAll(".page-layout h3").Select(heading => heading.Id));
        Assert.Equal(["First contribution", "Second contribution", "Third contribution"],
            tab.FindAll(".page-layout .control-text").Select(control => control.TextContent));
    }

    [Theory]
    [InlineData("newspaper", false, false)]
    [InlineData("today", false, true)]
    [InlineData("today", true, false)]
    public async Task OnlyTodayLayoutChangesReplaceItsRenderedLayout(string changedPage, bool reset, bool showSaved)
    {
        // Arrange
        var (context, layout, changes, _) = EditorContext();
        await using var _ = context;
        var available = new TestPageBlock("generic-card", Card.Create().Text("Contributed content").Build());
        var unavailable = new TestPageBlock("unavailable-card", null);
        context.Services.AddSingleton<IPageBlock>(available);
        context.Services.AddSingleton<IPageBlock>(unavailable);
        if (reset)
            layout.Today = ContributedLayout();

        var tab = Render(context, OwnerContext());
        layout.Today = reset ? null : ContributedLayout();

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, IUserPageLayouts.Changed(changedPage)));

        // Assert
        if (!showSaved)
        {
            tab.WaitForAssertion(() =>
            {
                Assert.DoesNotContain("Contributed content", tab.Markup);
                Assert.Single(tab.FindAll(".page-layout #today-agenda-heading"));
                Assert.Single(tab.FindAll(".page-layout #today-needs-you-heading"));
            });
            if (!reset)
                Assert.Null(available.User);
            return;
        }

        tab.WaitForAssertion(() =>
        {
            Assert.Equal(2, tab.FindAll(".page-layout__row").Count);
            Assert.Equal(["Contributed content", "Needs you", "Today’s timeline"],
                tab.FindAll(".page-layout .adaptive-card p, .page-layout #today-needs-you-heading, .page-layout #today-agenda-heading")
                    .Select(element => element.TextContent.Trim()));
            Assert.Single(tab.FindAll(".page-layout #today-now-next-heading"));
            Assert.Empty(tab.FindAll(".today-highlights .agenda-day"));
            Assert.DoesNotContain("Block failed", tab.Markup);
            Assert.Equal(OwnerId, available.User?.Id);
            Assert.Same(available.User, unavailable.User);
        });
    }

    [Fact]
    public async Task AContributedLayoutBlockReturnsInItsSavedPositionWhenAvailableAgain()
    {
        // Arrange
        var (context, layout, changes, _) = EditorContext();
        await using var _ = context;
        var unavailable = new TestPageBlock("unavailable-card", null);
        context.Services.AddSingleton<IPageBlock>(new TestPageBlock("generic-card", Card.Create().Text("Contributed content").Build()));
        context.Services.AddSingleton<IPageBlock>(unavailable);
        layout.Today = ContributedLayout();
        var tab = Render(context, OwnerContext());
        tab.WaitForElement(".adaptive-card p");
        unavailable.Card = Card.Create().Text("Restored content").Build();

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.News));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(["Restored content", "Contributed content"],
            tab.FindAll(".page-layout__column").First().QuerySelectorAll(".adaptive-card p").Select(element => element.TextContent.Trim())));
    }

    private static PageLayout ContributedLayout() => new([
        new PageRow([new PageColumn(["unavailable-card", "generic-card"]), new PageColumn(["today-needs-you"])]),
        new PageRow([new PageColumn(["missing-card"])]),
        new PageRow([new PageColumn(["today-agenda", "today-now-next"])]),
    ]);

    [Fact]
    public async Task AnInitialLayoutReadFailureShowsTheDefaultLayout()
    {
        // Arrange
        var (context, layout, _, _) = EditorContext();
        await using var _ = context;
        layout.Today = NeedsYouLayout();
        layout.ReadFailure = new TimeoutException();

        // Act
        var tab = Render(context, OwnerContext());

        // Assert
        Assert.Single(tab.FindAll(".page-layout #today-agenda-heading"));
        Assert.Contains("Showing the default layout.", tab.Find("[data-state=page-layout-unavailable]").TextContent);
    }

    [Fact]
    public async Task RetryingAFailedLayoutReadShowsTheSavedLayout()
    {
        // Arrange
        var (context, layout, _, _) = EditorContext();
        await using var _ = context;
        layout.Today = NeedsYouLayout();
        layout.ReadFailure = new TimeoutException();
        var tab = Render(context, OwnerContext());
        layout.ReadFailure = null;

        // Act
        await Button(tab, "Try again").ClickAsync(new());

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".page-layout #today-needs-you-heading")));
        Assert.Empty(tab.FindAll("[data-state=page-layout-unavailable]"));
    }

    [Fact]
    public async Task ALaterLayoutReadFailureKeepsTheLastLoadedLayoutVisible()
    {
        // Arrange
        var (context, layout, changes, _) = EditorContext();
        await using var _ = context;
        layout.Today = NeedsYouLayout();
        var tab = Render(context, OwnerContext());
        tab.WaitForElement(".page-layout #today-needs-you-heading");
        layout.ReadFailure = new TimeoutException();

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, IUserPageLayouts.Changed("today")));

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("Showing the last loaded layout.", tab.Find("[data-state=page-layout-unavailable]").TextContent));
        Assert.Single(tab.FindAll(".page-layout #today-needs-you-heading"));
    }

    private static PageLayout NeedsYouLayout() => new([new PageRow([new PageColumn(["today-needs-you"])])]);

    private sealed class FakeLayouts : IUserPageLayouts
    {
        public Dictionary<string, PageLayout> Saved { get; } = new(StringComparer.Ordinal);
        public PageLayout? Today
        {
            get => Saved.GetValueOrDefault("today");
            set => Set("today", value);
        }
        public Exception? ReadFailure { get; set; }
        public Exception? WriteFailure { get; set; }
        public List<(string PageId, PageLayout? Layout)> Writes { get; } = [];
        public TaskCompletionSource? PendingRead { get; set; }
        public async Task<PageLayout?> GetAsync(string pageId, CancellationToken ct)
        {
            if (PendingRead is { } pending)
                await pending.Task;
            return ReadFailure is { } failure ? throw failure : Saved.GetValueOrDefault(pageId);
        }

        public Task SaveAsync(string pageId, PageLayout layout, CancellationToken ct)
        {
            if (WriteFailure is { } failure)
                return Task.FromException(failure);
            Writes.Add((pageId, layout));
            Set(pageId, layout);
            return Task.CompletedTask;
        }

        public Task ResetAsync(string pageId, CancellationToken ct)
        {
            if (WriteFailure is { } failure)
                return Task.FromException(failure);
            Writes.Add((pageId, null));
            Set(pageId, null);
            return Task.CompletedTask;
        }

        private void Set(string pageId, PageLayout? layout)
        {
            if (layout is null)
                Saved.Remove(pageId);
            else
                Saved[pageId] = layout;
        }
    }

    private sealed class TestPageBlock(string id, Card? card) : IPageBlock
    {
        public Card? Card { get; set; } = card;
        public ITayOsUser? User { get; private set; }
        public PageBlockInfo Info => new(id, id);
        public IReadOnlyList<ChangeTopic> RefreshTopics => [ChangeTopic.News];
        public string FallbackText => "Block failed";
        public Task<Card?> GetCardAsync(ITayOsUser user, CancellationToken cancellationToken)
        {
            User = user;
            return Task.FromResult(Card);
        }
    }

    [Fact]
    public async Task ModuleCardsRenderByPlacementAndOrder()
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        var (top, later, earlier) = AddModuleCards(context, new FakeOwnerChanges(OwnerId));

        // Act
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));

        // Assert
        Assert.Equal("Top card", tab.Find(".page-layout__row:first-child .adaptive-card").TextContent.Trim());
        Assert.Equal(["Earlier card", "Later card"],
            tab.FindAll(".page-layout__row:nth-child(2) .adaptive-card p").Select(text => text.TextContent.Trim()));
        Assert.Equal((1, 1, 1), (top.Reads, later.Reads, earlier.Reads));
    }

    [Fact]
    public async Task ModuleCardActionsReachTheRegisteredHandler()
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        AddModuleCards(context, new FakeOwnerChanges(OwnerId));
        var handler = JobCards.AddHandler(context, OwnerId);
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));

        // Act
        await tab.Find(".page-layout .card-actions button").ClickAsync(new());

        // Assert
        Assert.Equal((JobCards.Verb, "module"), (Assert.Single(handler.Requests).Verb, handler.Requests[0].Data["id"]));
    }

    [Theory]
    [InlineData("news", true, 2, 1)]
    [InlineData("mail", true, 1, 2)]
    [InlineData("news", false, 1, 1)]
    public async Task ModuleCardsRefreshOnlyForTheirOwnersMatchingTopics(string topic, bool sameOwner, int topReads, int laterReads)
    {
        // Arrange
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        var (top, later, earlier) = AddModuleCards(context, changes);
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));

        // Act
        await tab.InvokeAsync(() => changes.Publish(sameOwner ? OwnerId : Guid.NewGuid(),
            topic == "news" ? ChangeTopic.News : ChangeTopic.Account("mail")));

        // Assert
        Assert.Equal((topReads, laterReads, 1), (top.Reads, later.Reads, earlier.Reads));
    }

    private static (FakeTodayCardContributor Top, FakeTodayCardContributor Later, FakeTodayCardContributor Earlier) AddModuleCards(
        BunitContext context, FakeOwnerChanges changes)
    {
        var top = new FakeTodayCardContributor("module-top", TodayCardPlacement.Top, 0, [ChangeTopic.News],
            _ => Task.FromResult<Card?>(Card.Create().Text("Top card").Build("Top fallback")));
        var later = new FakeTodayCardContributor("module-later", TodayCardPlacement.Side, 10, [ChangeTopic.Account("mail")],
            _ => Task.FromResult<Card?>(Card.Create().Text("Later card")
                .ActionSet(CardAction.Submit("Run", JobCards.Verb, new Dictionary<string, string> { ["id"] = "module" }))
                .Build("Later fallback")));
        var earlier = new FakeTodayCardContributor("module-earlier", TodayCardPlacement.Side, -10, [],
            _ => Task.FromResult<Card?>(Card.Create().Text("Earlier card").Build("Earlier fallback")));
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.AddCurrentUser();
        context.Services.AddSingleton<ITodayCardContributor>(top);
        context.Services.AddSingleton<ITodayCardContributor>(later);
        context.Services.AddSingleton<ITodayCardContributor>(earlier);
        return (top, later, earlier);
    }

    [Fact]
    public async Task FailedModuleCardShowsItsFallbackWithoutHidingOtherContributions()
    {
        // Arrange
        var failed = new FakeTodayCardContributor("module-failed", TodayCardPlacement.Side, 0, [],
            _ => Task.FromException<Card?>(new InvalidOperationException("The module card failed.")),
            "The module card is unavailable.");
        var invalid = new FakeTodayCardContributor("module-invalid", TodayCardPlacement.Side, 1, [],
            _ => Task.FromResult<Card?>(Card.Create().Text("<b>unsafe</b>").Build()),
            "The invalid module card is unavailable.");
        var timedOut = new FakeTodayCardContributor("module-timeout", TodayCardPlacement.Side, 2, [],
            _ => Task.FromException<Card?>(new TaskCanceledException()),
            "The slow module card timed out.");
        var working = new FakeTodayCardContributor("module-working", TodayCardPlacement.Side, 2, [],
            _ => Task.FromResult<Card?>(Card.Create().Text("Working card").Build()));
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        context.Services.AddSingleton<ITodayCardContributor>(failed);
        context.Services.AddSingleton<ITodayCardContributor>(invalid);
        context.Services.AddSingleton<ITodayCardContributor>(timedOut);
        context.Services.AddSingleton<ITodayCardContributor>(working);
        context.AddCurrentUser(OwnerId);

        // Act
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));

        // Assert
        Assert.Equal(["The module card is unavailable.", "The invalid module card is unavailable.", "The slow module card timed out."],
            tab.FindAll(".page-layout .control-text").Select(text => text.TextContent.Trim()));
        Assert.Contains("Working card", tab.Find(".page-layout .adaptive-card").TextContent);
    }

    [Fact]
    public async Task TopicRefreshDuringInitialCardLoadDoesNotRestoreStaleContent()
    {
        // Arrange
        var changes = new FakeOwnerChanges(OwnerId);
        var initialCard = new TaskCompletionSource<Card?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initialLoadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var contributor = new FakeTodayCardContributor("module-race", TodayCardPlacement.Side, 0, [ChangeTopic.News],
            async cancellationToken =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                {
                    initialLoadStarted.SetResult();
                    return await initialCard.Task.WaitAsync(cancellationToken);
                }
                return Card.Create().Text("Fresh card").Build();
            });
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.Services.AddSingleton<ITodayCardContributor>(contributor);
        context.AddCurrentUser(OwnerId);
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));

        await initialLoadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.News));

        // Act
        initialCard.SetResult(Card.Create().Text("Stale card").Build());

        // Assert
        tab.WaitForAssertion(() =>
        {
            Assert.Contains("Fresh card", tab.Find(".page-layout .adaptive-card").TextContent);
            Assert.DoesNotContain("Stale card", tab.Markup);
        });
        Assert.Equal(2, reads);
    }

    [Fact]
    public async Task ReloadsModuleCardsWhenTheCurrentOwnerChanges()
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false), cascadeUser: false);
        var currentUser = new TestCurrentUser(OwnerId, new FakeOwnerChanges(OwnerId));
        currentUser.Features.Set<IUserPageLayouts>(new FakeLayouts());
        var contributor = new FakeTodayCardContributor("module-owner", TodayCardPlacement.Side, 0, [],
            _ => Task.FromResult<Card?>(Card.Create().Text($"Owner {currentUser.Id}").Build()));
        context.Services.AddSingleton<ITodayCardContributor>(contributor);
        context.Services.AddCascadingValue<ITayOsUser>(_ => currentUser);
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));
        var beforeOwnerChange = tab.Markup;
        var nextOwner = Guid.NewGuid();
        currentUser.Id = nextOwner;

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context,
            new PaneViewContext([], null, default, default, OwnerId: nextOwner)));

        // Assert
        Assert.Contains($"Owner {OwnerId}", beforeOwnerChange);
        Assert.Contains($"Owner {nextOwner}", tab.Markup);
        Assert.Equal(2, contributor.Reads);
    }

    [Fact]
    public async Task ChangingPaneOwnerClearsModuleCardsAndDoesNotReadForTheWrongUser()
    {
        // Arrange
        var contributor = new FakeTodayCardContributor("module-owner", TodayCardPlacement.Side, 0, [],
            _ => Task.FromResult<Card?>(Card.Create().Text("Owner-specific card").Build()));
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        context.Services.AddSingleton<ITodayCardContributor>(contributor);
        context.AddCurrentUser(OwnerId);
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));
        tab.WaitForElement(".adaptive-card");
        var beforeOwnerChange = tab.Markup;

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context,
            new PaneViewContext([], null, default, default, OwnerId: Guid.NewGuid())));

        // Assert
        Assert.Contains("Owner-specific card", beforeOwnerChange);
        Assert.Empty(tab.FindAll(".adaptive-card"));
        Assert.Equal(1, contributor.Reads);
    }

    [Fact]
    public async Task MailContributionShowsOnlyDigestCounts()
    {
        // Arrange
        await using var context = CreateMailContributionContext(new FakeOrchestrator());

        // Act
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));

        // Assert
        Assert.Contains("1 FYI", tab.Find(".digest-counts").TextContent);
        Assert.Contains("1 junk", tab.Find(".digest-counts").TextContent);
        Assert.Empty(tab.FindAll(".inbox-briefing"));
        Assert.DoesNotContain("Sign budget", tab.Markup);
    }

    [Fact]
    public async Task ReviewingMailCleanupOpensTheSelectedBriefingWithoutQueuingWork()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateMailContributionContext(orchestrator);
        PaneDestination? destination = null;
        context.RenderTree.Add<CascadingValue<PaneNavigation>>(p => p.Add(c => c.Value,
            new(new("today"), EventCallback.Factory.Create<PaneDestination>(this, value => destination = value))));
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));

        // Act
        await tab.InvokeAsync(() => Button(tab, "Review cleanup").Click());

        // Assert
        Assert.Equal(PaneDestination.MailBriefing("outlook-1"), destination);
        Assert.Empty(orchestrator.Requests);
    }

    [Fact]
    public async Task RefreshingTheMailContributionQueuesABriefingDigestForItsOwner()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateMailContributionContext(orchestrator);
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));

        // Act
        await tab.InvokeAsync(() => Button(tab, "Refresh briefing").Click());

        // Assert
        var refresh = Assert.Single(orchestrator.Requests);
        Assert.Equal((OwnerId, MailJobKinds.DigestInboxBriefing, "outlook-1"),
            (refresh.OwnerId, refresh.Request.Kind, refresh.Request.ConnectionAlias));
    }

    private static BunitContext CreateMailContributionContext(FakeOrchestrator orchestrator)
    {
        var context = CreateContext(orchestrator: orchestrator);
        context.Services.AddSingleton<IOwnerChanges>(new FakeOwnerChanges(OwnerId));
        context.Services.AddSingleton<IInboxBriefingInputs>(new FakeBriefing());
        context.Services.AddPaneView<MailPaneView>();
        return context;
    }

    [Fact]
    public async Task ATodayItemThatFailsToRenderDoesNotHideTheOthers()
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox());
        context.Services.AddPaneView<FailingPane>();

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("This control couldn't be shown.", tab.Find(".page-layout [role=alert] p").TextContent);
        Assert.Single(tab.FindAll(".page-layout #today-now-next-heading"));
        Assert.Single(tab.FindAll(".page-layout #today-needs-you-heading"));
    }

    [Fact]
    public async Task UnselectedCalendarsAreHiddenAndDeselectionAppliesWithoutReload()
    {
        // Arrange
        var calendars = new FakeCalendars(Account(
            ("work", "Work", [Event("Standup", 10, 11)]),
            ("home", "Home", [Event("Dentist", 14, 15)])));
        await using var context = CreateContext(calendars);
        var changes = new FakeOwnerChanges(OwnerId);
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.AddCurrentUser();
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));
        tab.WaitForState(() => tab.Markup.Contains("Dentist"));
        await ToggleSources(tab);
        calendars.Accounts![0].Excluded.Add("home");

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, CalendarChangeTopics.Calendar("outlook-1")));

        // Assert
        Assert.Contains("Standup", tab.Markup);
        Assert.DoesNotContain("Dentist", tab.Markup);
        Assert.DoesNotContain("Home", tab.Find("#today-sources").TextContent);
        Assert.Empty(tab.FindAll("#today-sources input[type=checkbox]"));
        Assert.Empty(calendars.Inclusions);
    }

    [Fact]
    public async Task NoSelectedCalendarsSaysWhereToChooseThemWithoutAShortcut()
    {
        // Arrange
        var calendars = new FakeCalendars(Account(("work", "Work", [Event("Standup", 10, 11)])));
        calendars.Accounts![0].Excluded.Add("work");
        await using var context = CreateContext(calendars);
        PaneDestination? destination = null;
        context.RenderTree.Add<CascadingValue<PaneNavigation>>(p => p.Add(c => c.Value,
            new(new("today"), EventCallback.Factory.Create<PaneDestination>(this, value => destination = value))));
        // Act
        var tab = Render(context);

        // Assert
        Assert.DoesNotContain("Standup", tab.Markup);
        Assert.Contains("No calendars are selected", tab.Find("[data-state=no-agenda]").TextContent);
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Contains("Choose calendars"));
        Assert.Null(destination);
    }

    [Theory]
    [InlineData("Handled", PaneInboxDismissal.Handled)]
    [InlineData("Not for me", PaneInboxDismissal.NotForMe)]
    public async Task NeedsYouDismissesImmediatelyAndOffersUndo(string label, PaneInboxDismissal disposition)
    {
        // Arrange
        var gate = new TaskCompletionSource();
        var inbox = InboxWithContract(gate);
        await using var context = CreateContext(inbox: inbox);
        var tab = Render(context);
        var dismiss = tab.FindAll(".today-row-actions button").First(button => button.TextContent.Trim() == label);

        // Act
        var click = dismiss.ClickAsync(new());

        // Assert
        try
        {
            tab.WaitForAssertion(() => Assert.DoesNotContain("Contract to sign", tab.Markup));
        }
        finally
        {
            gate.SetResult();
            await click;
        }

        Assert.Equal((OwnerId, "gmail-1", "a", disposition), Assert.Single(inbox.Dismissed));
        Assert.All(inbox.Reads, owner => Assert.Equal(OwnerId, owner));
        Assert.DoesNotContain("Contract to sign", tab.Markup);
        Assert.Contains("Reply to Bob", tab.Markup);
        Assert.Single(tab.FindAll(".today-undo"));
    }

    [Fact]
    public async Task NeedsYouShowsTheSavedMessageDetails()
    {
        // Arrange
        await using var context = CreateContext(inbox: InboxWithContract());

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("The contract requires your signature.", tab.Find(".today-message__why").TextContent);
        Assert.Contains("Legal sent a contract.", tab.Find(".today-message__summary").TextContent);
        Assert.Contains("Projects", tab.Find(".today-message__meta").TextContent);
        Assert.Equal("1 h ago", tab.Find(".today-message time").TextContent);
    }

    [Theory]
    [InlineData("Handled")]
    [InlineData("Not for me")]
    public async Task UndoRestoresADismissedNeedsYouMessage(string label)
    {
        // Arrange
        await using var context = CreateContext(inbox: InboxWithContract());
        var tab = Render(context);
        await tab.FindAll(".today-row-actions button").First(button => button.TextContent.Trim() == label).ClickAsync(new());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Undo").Click());

        // Assert
        Assert.Contains("Contract to sign", tab.Markup);
        Assert.Empty(tab.FindAll(".today-undo"));
    }

    private static FakeInbox InboxWithContract(TaskCompletionSource? dismissalGate = null)
    {
        var message = Message("a", "Contract to sign") with
        {
            BriefingWhy = "The contract requires your signature.", BriefingSummary = "Legal sent a contract.", FolderName = "Projects"
        };
        return new(new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 2,
            [message, Message("b", "Reply to Bob")]))) { PauseDismissal = dismissalGate };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefreshingOneSourceQueuesItsOwnerScopedJob(bool calendar)
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var jobsChanged = 0;
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox(), orchestrator);
        var paneContext = new PaneViewContext([], null, default, default,
            EventCallback.Factory.Create(this, () => jobsChanged++));
        var tab = Render(context, paneContext);
        await ToggleSources(tab);
        var label = calendar ? "Refresh calendars for Alice Outlook" : "Refresh Inbox for Alice Gmail";

        // Act
        await tab.InvokeAsync(() => Button(tab, label).Click());

        // Assert
        Assert.Equal("Alice Outlook", tab.Find("fieldset:has(button[aria-label='Refresh calendars for Alice Outlook']) legend").TextContent);
        Assert.Contains("Alice Gmail", tab.Find("fieldset:has(button[aria-label='Refresh Inbox for Alice Gmail']) legend").TextContent);
        Assert.Equal(1, jobsChanged);
        var queued = Assert.Single(orchestrator.Requests);
        Assert.Equal((OwnerId, "Today", calendar ? CalendarJobKinds.SyncCalendar : MailJobKinds.SyncInbox, calendar ? "outlook-1" : "gmail-1"),
            (queued.OwnerId, queued.Request.Source, queued.Request.Kind, queued.Request.ConnectionAlias));
    }

    [Fact]
    public async Task ActiveJobsDisableTheirSourceRefreshButtons()
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox());
        var tab = Render(context);
        await ToggleSources(tab);

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, ActiveSourceJobs()));

        // Assert
        Assert.True(Button(tab, "Refresh calendars for Alice Outlook").HasAttribute("disabled"));
        Assert.Equal("true", Button(tab, "Refresh calendars for Alice Outlook").GetAttribute("aria-busy"));
        Assert.True(Button(tab, "Refresh Inbox for Alice Gmail").HasAttribute("disabled"));
        Assert.Equal("Refreshing Inbox for Alice Gmail…", Button(tab, "Refresh Inbox for Alice Gmail").GetAttribute("title"));
    }

    [Fact]
    public async Task TheActiveJobsPillShowsTheCountAndOpensWorkstreams()
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox());
        PaneDestination? destination = null;
        context.RenderTree.Add<CascadingValue<PaneNavigation>>(p => p.Add(c => c.Value,
            new(new("today"), EventCallback.Factory.Create<PaneDestination>(this, value => destination = value))));
        var tab = Render(context, ActiveSourceJobs());

        // Act
        await tab.Find(".today-jobs-pill").ClickAsync(new());

        // Assert
        Assert.Equal("Running · 2", tab.Find(".today-jobs-pill").TextContent.Trim());
        Assert.Equal(new PaneDestination("workstreams"), destination);
    }

    private static PaneViewContext ActiveSourceJobs() => new(
        [Job("cal", CalendarJobKinds.SyncCalendar, "outlook-1", WorkItemStatus.Running),
            Job("inbox", MailJobKinds.SyncInbox, "gmail-1", WorkItemStatus.Queued),
            Job("old", MailJobKinds.SyncInbox, "gmail-1", WorkItemStatus.Completed)], null, default, default);

    [Fact]
    public async Task SourcesStartCollapsed()
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox());

        // Act
        var tab = Render(context);

        // Assert
        Assert.Empty(tab.FindAll("#today-sources, .today-refresh"));
    }

    [Fact]
    public async Task RefreshAllQueuesEveryCalendarAndInbox()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var jobsChanged = 0;
        var inbox = new FakeInbox(new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 0, [])));
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), inbox, orchestrator);
        var tab = Render(context, new PaneViewContext([], null, default, default, EventCallback.Factory.Create(this, () => jobsChanged++)));

        await ToggleSources(tab);
        var refresh = tab.Find("#today-sources .today-refresh");

        // Act
        await tab.InvokeAsync(() => refresh.Click());

        // Assert
        Assert.Equal(1, jobsChanged);
        Assert.Contains("Refreshing 2 sources.", tab.Find(".today-notice").TextContent);
        Assert.Collection(orchestrator.Requests,
            queued => Assert.Equal((OwnerId, "Today", CalendarJobKinds.SyncCalendar, "outlook-1"),
                (queued.OwnerId, queued.Request.Source, queued.Request.Kind, queued.Request.ConnectionAlias)),
            queued => Assert.Equal((OwnerId, "Today", MailJobKinds.SyncInbox, "gmail-1"),
                (queued.OwnerId, queued.Request.Source, queued.Request.Kind, queued.Request.ConnectionAlias)));
    }

    [Theory]
    [InlineData(false, "Refresh all sources")]
    [InlineData(true, "Refreshing sources…")]
    public async Task RefreshAllIsDisabledOnlyWhileASourceIsRefreshing(bool running, string label)
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), WithMailbox());
        WorkItemProgress[] jobs = running ? [Job("cal", CalendarJobKinds.SyncCalendar, "outlook-1", WorkItemStatus.Queued)] : [];
        var tab = Render(context, new PaneViewContext(jobs, null, default, default));

        // Act
        await ToggleSources(tab);

        // Assert
        var refresh = tab.Find(".today-refresh");
        Assert.Equal(running, refresh.HasAttribute("disabled"));
        Assert.Contains(label, refresh.TextContent);
        if (running)
            Assert.Equal("Refreshing 1 of 2 sources…", tab.Find(".today-refresh-progress").TextContent);
    }

    [Fact]
    public async Task RefreshQueuesTheRemainingSourcesWhenOneCannotBeQueued()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator { Failure = new InvalidOperationException("Disconnected.") };
        var jobsChanged = 0;
        var inbox = new FakeInbox(new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 0, [])));
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), inbox, orchestrator);
        var tab = Render(context, new PaneViewContext([], null, default, default, EventCallback.Factory.Create(this, () => jobsChanged++)));

        await ToggleSources(tab);

        // Act
        await tab.InvokeAsync(() => tab.Find(".today-refresh").Click());

        // Assert
        Assert.Equal(1, jobsChanged);
        Assert.Equal((MailJobKinds.SyncInbox, "gmail-1"), (Assert.Single(orchestrator.Requests).Request.Kind, orchestrator.Requests[0].Request.ConnectionAlias));
        Assert.Equal("Refreshing 1 source. 1 source couldn't be refreshed. Check Accounts, then try again.", tab.Find(".today-notice").TextContent);
    }

    [Fact]
    public async Task RefreshAllSkipsSourcesThatAreAlreadyRefreshing()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var accounts = new[] { Account(("work", "Work", []))[0], new CalendarAccount("outlook-2", "Bob Outlook", null, [], null) };
        await using var context = CreateContext(new FakeCalendars(accounts),
            new FakeInbox(new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 0, []))), orchestrator);
        var services = context.Services;
        await using var state = new TodayPaneState(services.GetRequiredService<ICalendarPaneSource>(), services.GetRequiredService<ITodayPaneInbox>(),
            services.GetRequiredService<IPaneFailures>(), services.GetRequiredService<TimeProvider>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new TestCurrentUser(OwnerId, services));
        await state.LoadAsync([], () => Task.CompletedTask);
        IReadOnlyList<WorkItemProgress> jobs =
            [Job("cal", CalendarJobKinds.SyncCalendar, "outlook-1", WorkItemStatus.Running), Job("old", MailJobKinds.SyncInbox, "gmail-1", WorkItemStatus.Failed)];

        // Act
        await state.RefreshAllAsync(jobs, () => Task.CompletedTask);

        // Assert
        Assert.False(state.CanRefreshAll(jobs));
        Assert.Equal([(CalendarJobKinds.SyncCalendar, "outlook-2"), (MailJobKinds.SyncInbox, "gmail-1")],
            orchestrator.Requests.Select(r => (r.Request.Kind, r.Request.ConnectionAlias!)));
        Assert.Equal("Refreshing 2 sources.", state.Notice);
    }

    [Theory]
    [InlineData(false, "false")]
    [InlineData(true, "true")]
    public async Task RefreshIsHighlightedOnlyWhenSourcesAreStaleOrFailed(bool syncFailed, string warning)
    {
        // Arrange
        var inbox = new FakeInbox(new PaneInboxToday([Gmail with { SyncFailed = syncFailed }], new(PaneInboxGroup.NeedsYou, 0, [])));
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), inbox);
        var tab = Render(context);

        // Act
        await ToggleSources(tab);

        // Assert
        Assert.Equal(warning, tab.Find(".today-refresh").GetAttribute("data-warning"));
        if (syncFailed)
            Assert.Equal("true", tab.Find(".today-sources-toggle").GetAttribute("data-warning"));
    }

    [Fact]
    public async Task AnAgendaMissAfterARefreshShowsRefreshingAndQueuesOneRefreshPerKey()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var calendars = new FakeCalendars([Missing("refresh-1")]);
        await using var context = CreateContext(calendars, orchestrator: orchestrator);
        context.AddCurrentUser(OwnerId);

        var paneContext = new PaneViewContext([], null, default, default, OwnerId: OwnerId);
        var tab = Render(context, paneContext);

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, paneContext with { }));

        // Assert
        Assert.Contains("Refreshing…", tab.Markup);
        Assert.DoesNotContain("No saved events.", tab.Markup);
        var queued = Assert.Single(orchestrator.Requests);
        Assert.Equal((OwnerId, "refresh-1", CalendarJobKinds.SyncCalendar, "outlook-1"),
            (queued.OwnerId, queued.Request.Id, queued.Request.Kind, queued.Request.ConnectionAlias));

    }

    [Fact]
    public async Task ANewerAgendaRefreshKeyQueuesAnotherRefresh()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var calendars = new FakeCalendars([Missing("refresh-1")]);
        await using var context = CreateContext(calendars, orchestrator: orchestrator);
        var changes = new FakeOwnerChanges(OwnerId);
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.AddCurrentUser();
        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));
        calendars.Accounts = [Missing("refresh-2")];

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, CalendarChangeTopics.Calendar("outlook-1")));

        // Assert
        Assert.Equal(["refresh-1", "refresh-2"], orchestrator.Requests.Select(r => r.Request.Id));
    }

    [Fact]
    public async Task AFailedBackgroundQueueIsRetriedOnTheNextLoad()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator { Failure = new InvalidOperationException("Unavailable.") };
        await using var context = CreateContext(new FakeCalendars([Missing("refresh-1")]), orchestrator: orchestrator);
        var changes = new FakeOwnerChanges(OwnerId);
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.AddCurrentUser();

        var tab = Render(context, new PaneViewContext([], null, default, default, OwnerId: OwnerId));
        var requestsAfterFailure = orchestrator.Requests.ToArray();

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, CalendarChangeTopics.Calendar("outlook-1")));

        // Assert
        Assert.Empty(requestsAfterFailure);
        Assert.Equal("refresh-1", Assert.Single(orchestrator.Requests).Request.Id);
    }

    [Fact]
    public async Task AnAgendaMissThatNeedsReconnectAsksToReconnectWithoutQueueing()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeCalendars([Missing("refresh-1")]), orchestrator: orchestrator);

        // Act
        var tab = Render(context, new PaneViewContext(
            [Job("cal", CalendarJobKinds.SyncCalendar, "outlook-1", WorkItemStatus.Reconnect)], null, default, default));

        // Assert
        Assert.Contains("Reconnect this account in Accounts", tab.Markup);
        Assert.DoesNotContain("Refreshing…", tab.Markup);
        Assert.Empty(orchestrator.Requests);
    }

    [Fact]
    public async Task ADueAgendaStaysVisibleWhileOneBackgroundRefreshIsQueued()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var account = Account(("work", "Work", [Event("Standup", 10, 11)]))[0] with { RefreshKey = "refresh-1" };
        var never = new CalendarAccount("outlook-2", "Never synced", null, [], null);
        await using var context = CreateContext(new FakeCalendars([account, never]), orchestrator: orchestrator);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("Standup", tab.Markup);
        Assert.Equal("outlook-1", Assert.Single(orchestrator.Requests).Request.ConnectionAlias);
    }

    [Fact]
    public async Task TransientFailuresAreReportedAsUnavailable()
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(null, new TimeoutException()),
            new FakeInbox(null, new TimeoutException()));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal(PaneRegion.Top, tab.RegionOf("today-recovery"));
        var recovery = tab.Find("[data-state=today-recovery]");
        Assert.Contains("Calendar data is temporarily unavailable.", recovery.TextContent);
        Assert.Contains("Inbox data is temporarily unavailable.", recovery.TextContent);
        Assert.Empty(tab.FindAll("#today-agenda-heading, #today-needs-you-heading"));
        Assert.Equal("true", tab.Find(".today-sources-toggle").GetAttribute("data-warning"));
        Assert.Empty(tab.FindAll(".today-jobs-pill"));
    }

    [Fact]
    public async Task CurrentEventAndZoneFallbackUseTheSameClock()
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", [Event("Current call", 7.5, 8.5)]))),
            zone: "not-a-zone");

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("Happening now", tab.Find(".now-next").TextContent);
        Assert.Contains("Current call · ends in 30 min", tab.Find(".now-next").TextContent);
        Assert.Contains("Times are shown in UTC", tab.Find("[data-state=time-zone]").TextContent);
    }

    [Fact]
    public async Task DismissingTheZoneFallbackNoticeKeepsTheFallbackTimeZone()
    {
        // Arrange
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", [Event("Current call", 7.5, 8.5)]))),
            zone: "not-a-zone");
        var tab = Render(context);

        // Act
        await Button(tab, "Dismiss").ClickAsync(new());

        // Assert
        Assert.Empty(tab.FindAll("[data-state=time-zone]"));
        Assert.Contains("Time zone: UTC", tab.Markup);
    }

    [Theory]
    [InlineData("news", true, 1, 1)]
    [InlineData("inbox", false, 1, 1)]
    [InlineData("calendar", true, 2, 1)]
    [InlineData("inbox", true, 1, 2)]
    [InlineData("account", true, 2, 2)]
    public async Task SavedDataChangesReloadOnlyTheMatchingSources(string source, bool sameOwner, int calendarReads, int inboxReads)
    {
        // Arrange
        var calendars = new FakeCalendars(Account(("work", "Work", [])));
        var inbox = new FakeInbox(new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 0, [])));
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(calendars, inbox);
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.AddCurrentUser();
        var paneContext = new PaneViewContext([], null, default, default, OwnerId: OwnerId);
        var tab = Render(context, paneContext);

        var topic = source switch
        {
            "calendar" => CalendarChangeTopics.Calendar("outlook-1"),
            "inbox" => sameOwner ? MailChangeTopics.Inbox("gmail-1") : MailChangeTopics.Inbox(),
            "account" => ChangeTopic.Account("gmail-1"),
            _ => ChangeTopic.News,
        };

        // Act
        await tab.InvokeAsync(() => changes.Publish(sameOwner ? OwnerId : Guid.NewGuid(), topic));

        // Assert
        Assert.Equal((calendarReads, inboxReads), (calendars.Reads.Count, inbox.Reads.Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenderingTheSameOwnerDoesNotReloadSourcesEvenWhenJobsChange(bool changeJobs)
    {
        // Arrange
        var calendars = new FakeCalendars(Account(("work", "Work", [])));
        var inbox = WithMailbox();
        await using var context = CreateContext(calendars, inbox);
        var paneContext = new PaneViewContext([], null, default, default, OwnerId: OwnerId);
        var tab = Render(context, paneContext);
        var updated = changeJobs ? paneContext with { WorkItems = [Job("other", default, "", WorkItemStatus.Completed)] } : paneContext;

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, updated));

        // Assert
        Assert.Equal((1, 1), (calendars.Reads.Count, inbox.Reads.Count));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedRecommendationsRenderCardsAlongsidePlainItemsWhenACardIsValid(bool invalidOnly)
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        var done = RecommendationJob();
        if (invalidOnly)
            done = done with { Recommendations = [done.Recommendations[1]] };

        // Act
        var tab = Render(context, new PaneViewContext([done], null, default, default, OwnerId: OwnerId));

        // Assert
        const string recommendations = "section[aria-labelledby=today-recommendations-heading]";
        if (invalidOnly)
        {
            Assert.Equal("Old newsletters.", tab.Find($"{recommendations} .control-list__text").TextContent);
            Assert.Empty(tab.FindAll($"{recommendations} .adaptive-card"));
            return;
        }

        var rows = tab.FindAll($"{recommendations} li");
        Assert.Equal("Reply", rows[0].QuerySelector(".adaptive-card h3")!.TextContent);
        Assert.Equal(["Archive", "Review"], rows.Skip(1).Select(row => row.QuerySelector("strong")!.TextContent));
        Assert.Equal(["Old newsletters."], tab.FindAll($"{recommendations} .today-recommendations__text").Select(text => text.TextContent));
        Assert.All(rows, row => Assert.Equal("From Review the inbox", row.QuerySelector(".today-recommendations__source")!.TextContent));
    }

    [Fact]
    public async Task RecommendationCardActionsReachTheRegisteredHandlerAndShowTheResult()
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        var handler = JobCards.AddHandler(context, OwnerId);
        var tab = Render(context, new PaneViewContext([RecommendationJob()], null, default, default, OwnerId: OwnerId));
        const string recommendations = "section[aria-labelledby=today-recommendations-heading]";

        // Act
        await tab.Find($"{recommendations} .card-actions button").ClickAsync(new());

        // Assert
        Assert.Equal((JobCards.Verb, "Reply"), (Assert.Single(handler.Requests).Verb, handler.Requests[0].Data["id"]));
        Assert.Equal("Followed up on Reply", tab.Find($"{recommendations} .card-action-status").TextContent);

    }

    private static WorkItemProgress RecommendationJob() => Job("done", default, "", WorkItemStatus.Completed) with
    {
        Title = "Review the inbox",
        Recommendations =
        [
            new("rec", "Reply", "Confirm the date.") { CardJson = JobCards.Json("Reply") },
            new("rec2", "Archive", "Old newsletters.") { CardJson = JobCards.Invalid },
            new("rec3", "Review", ""),
        ],
    };

    [Fact]
    public async Task ManyRecommendationCardsKeepTheirActionStateAcrossRenders()
    {
        // Arrange
        await using var context = CreateContext(features: new(Mail: false, Calendar: false));
        var handler = JobCards.AddHandler(context, OwnerId);
        var done = Job("done", default, "", WorkItemStatus.Completed) with
        {
            Title = "Review the inbox",
            Recommendations = [.. Enumerable.Range(0, 100).Select(index =>
                new RecommendationItem($"rec{index}", $"Step {index}", "") { CardJson = JobCards.Json($"Step {index}") })],
        };
        var paneContext = new PaneViewContext([done], null, default, default, OwnerId: OwnerId);
        var tab = Render(context, paneContext);

        await tab.Find(".card-actions button").ClickAsync(new());

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, paneContext with { WorkItems = [done with { }] }));

        // Assert
        Assert.Single(handler.Requests);
        Assert.Equal("Followed up on Step 0", tab.Find(".card-action-status").TextContent);
    }

    private static BunitContext CreateContext(FakeCalendars? calendars = null, FakeInbox? inbox = null,
        FakeOrchestrator? orchestrator = null, string zone = "UTC", TodayPaneFeatures? features = null, bool cascadeUser = true)
    {
        features ??= BothSources;
        var context = new BunitContext();
        context.Services.AddSingleton(features);
        if (features.Calendar)
            context.Services.AddSingleton<ICalendarPaneSource>(calendars ?? new FakeCalendars([]));
        if (features.Mail)
            context.Services.AddSingleton<ITodayPaneInbox>(inbox ?? new FakeInbox(new PaneInboxToday([], new(PaneInboxGroup.NeedsYou, 0, []))));
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator ?? new FakeOrchestrator());
        context.Services.AddSingleton<IPaneFailures, FakeFailures>();
        context.Services.AddSingleton<TimeProvider>(new FixedTime());
        context.Services.AddLogging();
        context.Services.AddPaneView<TodayPaneView>();
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        if (cascadeUser)
            context.AddCurrentUser(OwnerId);
        context.JSInterop.SetupModule(ModulePath).Setup<string>("getTimeZone").SetResult(zone);
        PaneCardTests.SetupPreferences(context);
        return context;
    }

    private static readonly ChangeTopic WeatherSetupTopic = new("test.weather");

    private static PaneViewContext OwnerContext() => new([], null, default, default, OwnerId: OwnerId);

    private static (BunitContext, FakeOwnerChanges, FakeFeatureUser, FakeSetupSection<WeatherSource>, FakeSetupSection<FeedSource>) SetupContext(
        bool accounts, bool provider = true, FakeInbox? inbox = null)
    {
        var context = CreateContext(new FakeCalendars([]), inbox, cascadeUser: false);
        var changes = new FakeOwnerChanges(OwnerId);
        var user = new FakeFeatureUser(changes);
        if (accounts)
            user.Features.AddKeyed("work", new AccountSource());
        context.Services.AddSingleton<IOwnerChanges>(changes).AddCascadingValue<ITayOsUser>(services => user.AddPaneFeatures(services));
        var account = new FakeSetupSection<AccountSource>("accounts", provider
            ? new("Connect an account", default) { Href = "./connections/accounts/add?returnTo=", SameTab = true, Kind = PaneActionKind.Primary }
            : null);
        var weather = new FakeSetupSection<WeatherSource>("weather", new("Add a weather place", default)
            { Href = "./connections/weather/add", SameTab = true });
        var news = new FakeSetupSection<FeedSource>("news", new("Follow a feed", default)
            { Href = "./connections/news/add", SameTab = true });
        context.Services.AddSingleton<ISettingsSection>(weather).AddSingleton<ISettingsSection>(news).AddSingleton<ISettingsSection>(account);
        return (context, changes, user, weather, news);
    }

    private static FakeInbox WithMailbox() => new(new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 0, [])));

    private static IRenderedComponent<TodayTab> Render(BunitContext context, PaneViewContext? paneContext = null) =>
        context.Render<TodayTab>(parameters => parameters.Add(p => p.Title, "Today")
            .Add(p => p.Context, paneContext ?? new PaneViewContext([], null, default, default)));

    private static Task ToggleSources(IRenderedComponent<TodayTab> tab) =>
        tab.InvokeAsync(() => tab.Find(".today-sources-toggle").Click());

    private static AngleSharp.Dom.IElement Button<TPane>(IRenderedComponent<TPane> tab, string text) where TPane : IComponent =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == text || button.GetAttribute("aria-label") == text);

    private static CalendarAccount[] Account(params (string Id, string Name, CalendarEvent[] Events)[] calendars) =>
        [new("outlook-1", "Alice Outlook", new CalendarSnapshot(Now.AddDays(-1), Now.AddDays(8),
            calendars.Select(c => new ProviderCalendar(c.Id, c.Name, c.Events)).ToArray()), [], Now.AddMinutes(-10))];

    private static CalendarAccount Missing(string refreshKey) =>
        new("outlook-1", "Alice Outlook", null, [], Now.AddHours(-2)) { RefreshKey = refreshKey };

    private static CalendarEvent Event(string title, double start, double end) =>
        new(title, null, title, Now.AddHours(start - 8), Now.AddHours(end - 8), null, null, "busy", "accepted", false);

    private static PaneInboxMessage Message(string id, string subject) =>
        new(Gmail.Alias, id, "sender@example.test", subject, Now.AddHours(-1), false, null, null, "Reply");

    private static WorkItemProgress Job(string id, JobKind kind, string alias, WorkItemStatus status) =>
        new(id, "Today", kind.ToString(), status, 0, status.ToString(), Now, [], [], kind, alias);

    private sealed class FakeTodayCardContributor(string id, TodayCardPlacement placement, int order,
        IReadOnlyList<ChangeTopic> refreshTopics, Func<CancellationToken, Task<Card?>> getCard,
        string fallbackText = "This module card couldn't be loaded.") : ITodayCardContributor
    {
        public string Id { get; } = id;
        public TodayCardPlacement Placement { get; } = placement;
        public int Order { get; } = order;
        public IReadOnlyList<ChangeTopic> RefreshTopics { get; } = refreshTopics;
        public string FallbackText { get; } = fallbackText;
        public int Reads { get; private set; }

        public Task<Card?> GetCardAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return getCard(cancellationToken);
        }
    }

    private sealed class FakeCalendars(CalendarAccount[]? accounts, Exception? failure = null) : ICalendarPaneSource
    {
        public CalendarAccount[]? Accounts { get; set; } = accounts;
        public IReadOnlyList<PaneAccessGap> MissingRead { get; init; } = [];
        public List<DateTimeOffset> Reads { get; } = [];
        public List<(string, string, bool)> Inclusions { get; } = [];

        public Task<CalendarAccount[]> ReadAsync(CancellationToken ct)
        {
            Reads.Add(default);
            return failure is null ? Task.FromResult(Accounts!) : Task.FromException<CalendarAccount[]>(failure);
        }

        public Task<IReadOnlyList<PaneAccessGap>> ReadMissingReadAccessAsync(CancellationToken ct) => Task.FromResult(MissingRead);

        public Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct)
        {
            Inclusions.Add((alias, calendarId, included));
            return Task.FromResult(true);
        }
    }

    private sealed class FakeInbox(PaneInboxToday? today, Exception? failure = null) : ITodayPaneInbox
    {
        private PaneInboxToday? _today = today;
        public List<Guid> Reads { get; } = [];
        public List<(Guid, string, string, PaneInboxDismissal)> Dismissed { get; } = [];
        public TaskCompletionSource? PauseDismissal { get; init; }

        public Task<PaneInboxToday> GetTodayAsync(CancellationToken ct)
        {
            Reads.Add(OwnerId);
            return failure is null ? Task.FromResult(_today!) : Task.FromException<PaneInboxToday>(failure);
        }

        public async Task<Func<CancellationToken, Task<bool>>?> DismissAsync(PaneInboxMessage message,
            PaneInboxDismissal action, CancellationToken ct)
        {
            Dismissed.Add((OwnerId, message.MailboxAlias, message.MessageId, action));
            if (PauseDismissal is not null) await PauseDismissal.Task;
            var before = _today!;
            var remaining = before.NeedsYou.Messages.Where(m => m != message).ToArray();
            _today = before with { NeedsYou = before.NeedsYou with { Messages = remaining, Total = remaining.Length } };
            return _ =>
            {
                _today = before;
                return Task.FromResult(true);
            };
        }
    }

    private sealed class FakeOrchestrator : IAgentOrchestratorService
    {
        public List<(Guid OwnerId, TabWorkRequest Request)> Requests { get; } = [];
        public Exception? Failure { get; set; }

        public Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            if (Failure is { } failure)
            {
                Failure = null;
                return Task.FromException<WorkItemProgress>(failure);
            }
            Requests.Add((OwnerId, request));
            return Task.FromResult(new WorkItemProgress(request.Id, request.Source, request.Title, WorkItemStatus.Queued, 0,
                "Queued", Now, [], [], request.Kind, request.ConnectionAlias));
        }

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemProgress>>([]);

        public Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);

        public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, null)]
    [InlineData(true, true, true)]
    public async Task TodayIsUnknownOnlyWhenNoRequirementCanConfirmASource(bool failed, bool hasWeather, bool? expected)
    {
        // Arrange
        var user = new FakeFeatureUser(new FakeOwnerChanges(OwnerId));
        if (hasWeather)
            user.Features.Set(new WeatherSource());
        var view = new TodayPaneView([
            new TestSourceRequirement(() => failed ? throw new TimeoutException() : false),
            new TestSourceRequirement(() => user.Features.Get<WeatherSource>() is not null)]);
        // Act
        var result = await view.Visibility.Requirement!.ReadAsync(user, new FakeFailures(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);

        // Assert
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, true)]
    public async Task AnUnknownRequirementDoesNotPreventOrFromConfirmingAnotherSource(bool hasWeather, bool? expected)
    {
        // Arrange
        var user = new FakeFeatureUser(new FakeOwnerChanges(OwnerId));
        if (hasWeather)
            user.Features.Set(new WeatherSource());
        var unknown = UserFeatureRequirement.Any([static (_, _) => Task.FromException<bool>(new TimeoutException())]);
        var either = unknown.Or(UserFeatureRequirement.Any<WeatherSource>());
        // Act
        var result = await either.ReadAsync(user, new FakeFailures(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);

        // Assert
        Assert.Equal(expected, result);
    }

    private sealed class TestSourceRequirement(Func<bool> hasSource) : ITodaySourceRequirement
    {
        public Task<bool> HasSourceAsync(ITayOsUser user, CancellationToken ct) => Task.FromResult(hasSource());
    }

    private sealed class FakeSetupSection<T>(string id, PaneButton? choice) : ISettingsSection where T : class
    {
        public Exception? Failure { get; set; }
        public string Id => id;
        public string Title => id;
        public string Icon => "";
        public RenderFragment<PaneViewContext> Content => _ => _ => { };
        public UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Any<T>((_, _) =>
            Failure is { } failure ? Task.FromException(failure) : Task.CompletedTask);
        public IEnumerable<PaneControl> SetupActions => choice is null ? [] : [new PaneButtonControl(id, PaneRegion.Main, choice)];
    }

    private sealed class AccountSource;
    private sealed class WeatherSource;
    private sealed class FeedSource;

    private sealed class FakeFeatureUser : ITayOsUser
    {
        private readonly FakeOwnerChanges _changes;

        public FakeFeatureUser(FakeOwnerChanges changes)
        {
            _changes = changes;
            Features.Set<IUserChanges>(new Changes(changes));
        }

        public Guid Id => OwnerId;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => _changes.Watch(WeatherSetupTopic);

        private sealed class Changes(FakeOwnerChanges changes) : IUserChanges
        {
            public IChangeToken Watch(ChangeTopic topic) => changes.Watch(topic);
        }
    }

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsSavedDataUnavailable(Exception exception) => false;
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ContributingPane : ControlPaneView<ContributionFixture>, IPaneView
    {
        public override string Id => "contributing";
        public override string Title => "Contributing";
        public override string Icon => "+";
        public IEnumerable<PaneControl> TodayControls =>
        [
            new PaneTextControl("first-contribution", PaneRegion.Side, "First contribution"),
            new PaneTextControl("second-contribution", PaneRegion.Side, "Second contribution"),
        ];
    }

    private sealed class SecondContributor : ControlPaneView<ContributionFixture>, IPaneView
    {
        public override string Id => "second";
        public override string Title => "Second";
        public override string Icon => "+";
        public IEnumerable<PaneControl> TodayControls => [new PaneTextControl("third-contribution", PaneRegion.Side, "Third contribution")];
    }

    private sealed class FailingPane : ControlPaneView<ContributionFixture>, IPaneView
    {
        public override string Id => "failing";
        public override string Title => "Failing";
        public override string Icon => "!";
        public IEnumerable<PaneControl> TodayControls => [PaneControl.For<FailingItem>("failing", PaneRegion.Side)];
    }

    private sealed class ContributionFixture : ControlPane
    {
        protected override IEnumerable<PaneControl> DescribeControls() => [];
    }

    private sealed class FailingItem : PaneControlComponent
    {
        protected override void OnInitialized() => throw new InvalidOperationException("Card failed.");
    }
}
