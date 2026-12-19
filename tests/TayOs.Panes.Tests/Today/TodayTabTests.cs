using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Today;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Today;

[Trait("Category", "Unit")]
public sealed class TodayTabTests
{
    private const string ModulePath = "./_content/TayOs.Panes/today.js";
    private static readonly Guid OwnerId = Guid.NewGuid();
    // Monday 8:00 UTC, before working hours.
    private static readonly DateTimeOffset Now = new(2026, 3, 9, 8, 0, 0, TimeSpan.Zero);
    private static readonly PaneInboxMailbox Gmail = new("gmail-1", "Alice Gmail", "Gmail", Now.AddMinutes(-5), null, false, false);

    [Fact]
    public async Task AgendaShowsOwnedEventsConflictsAndFreeTimeInTheDeviceTimeZone()
    {
        var calendars = new FakeCalendars(Account(
            ("work", "Work", [Event("Standup", 10, 11), Event("Design review", 10.5, 11.5)]),
            ("home", "Home", [Event("Dentist", 14, 15)])));
        await using var context = CreateContext(calendars);

        var tab = Render(context);

        Assert.Equal([OwnerId], calendars.Reads);
        Assert.Single(context.JSInterop.Invocations, invocation =>
            invocation.Identifier == "import" && Equals(invocation.Arguments[0], ModulePath));
        Assert.Contains("Time zone: UTC", tab.Markup);
        Assert.Contains("Standup", tab.Markup);
        Assert.Contains("Dentist", tab.Markup);
        Assert.Contains("Standup overlaps Design review", tab.Markup);
        Assert.Contains("Based on saved timed events.", tab.Markup);
        Assert.Equal("Mon, Mar 9", tab.Find(".pane-command-bar__badge").TextContent);
        var today = tab.Find(".agenda-day");
        Assert.StartsWith("Today: ", today.QuerySelector("h4")!.TextContent);
        Assert.Equal(["Overlap", "Overlap", null], today.QuerySelectorAll(".agenda-event")
            .Select(item => item.QuerySelector(".status-chip")?.TextContent));
        Assert.Empty(tab.FindAll("label.calendar-inclusion"));
    }

    [Fact]
    public async Task RendersTodayItemsRegisteredByEveryPaneInRegistrationOrder()
    {
        await using var context = CreateContext();
        context.Services.AddSingleton(new PaneViewManager([new ContributingPane(), new TodayPaneView()]));

        var tab = Render(context);

        Assert.Equal(["today-agenda-heading"], tab.FindAll(".today-dashboard__main h3").Select(heading => heading.Id));
        Assert.Equal(["contributed-item", "today-needs-you-heading", "today-jobs-heading"],
            tab.FindAll(".today-dashboard__side h3").Select(heading => heading.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MailContributionDrillsIntoSyncedMailAndQueuesOnlyReviewedCleanup(bool approveUnsubscribe)
    {
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(orchestrator: orchestrator);
        var inputs = new FakeOrchestrator.FakeBriefing();
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        context.Services.AddSingleton(new PaneViewManager([new TodayPaneView(), new MailPaneView()]));
        orchestrator.QueueResult = request => request.Kind == JobKind.PrepareBriefingCleanup ? inputs.Plan.Id.ToString() : request.Id;

        var tab = Render(context);
        Assert.Equal(["today-agenda-heading", "inbox-briefing-title"], tab.FindAll(".today-dashboard__main h3").Select(h => h.Id));
        var card = tab.Find(".inbox-briefing");
        Assert.Contains("Why it needs you: You were asked to sign.", card.TextContent);
        Assert.Contains("Just so you know", card.TextContent);
        Assert.Contains("Junk to approve", card.TextContent);
        Assert.DoesNotContain("Synthetic <preview>", card.TextContent);

        await tab.InvokeAsync(() => tab.Find(".inbox-briefing details button").Click());
        Assert.Contains("Synthetic &lt;preview&gt;", tab.Markup);
        Assert.Equal((OwnerId, "outlook-1", "needs"), Assert.Single(inputs.Originals));

        await tab.InvokeAsync(() => Button(tab, "Apply all").Click());
        var prepare = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, prepare.OwnerId);
        Assert.Equal(JobKind.PrepareBriefingCleanup, prepare.Request.Kind);
        Assert.Equal(new BriefingCleanupRequest(inputs.Briefing.JobId, inputs.Briefing.Revision, BriefingCleanupScope.All, false), prepare.Request.BriefingCleanup);
        Assert.Contains("Preparing the review", tab.Markup);

        tab.Render(parameters => parameters.Add(p => p.Context, new PaneViewContext(
            [Job(inputs.Plan.Id.ToString(), JobKind.PrepareBriefingCleanup, "outlook-1", WorkItemStatus.Completed)], null, default, default)));
        var review = tab.Find(".briefing-review");
        Assert.Contains("Move to Archive", review.TextContent);
        Assert.Contains("Move to Deleted Items", review.TextContent);
        Assert.DoesNotContain("Budget", review.TextContent);
        Assert.Contains("Unsubscribe is not available", review.TextContent);
        var unsubscribe = review.QuerySelectorAll("label").Single(l => l.TextContent.Contains("Also send", StringComparison.Ordinal))
            .QuerySelector("input")!;
        Assert.False(unsubscribe.HasAttribute("checked"));
        if (approveUnsubscribe)
        {
            await tab.InvokeAsync(() => unsubscribe.Change(true));
            Assert.Contains("Apply also sends 1 approved one-click unsubscribe request", tab.Find(".briefing-review").TextContent);
        }
        else
        {
            await tab.InvokeAsync(() => review.QuerySelectorAll("input")[1].Change(false));
        }

        await tab.InvokeAsync(() => Button(tab, "Apply").Click());
        var apply = orchestrator.Requests[1].Request;
        Assert.Equal(JobKind.ApplyCleanupPlan, apply.Kind);
        Assert.Equal("outlook-1", apply.ConnectionAlias);
        Assert.Equal(inputs.Plan.Id, apply.PreviewJobId);
        Assert.Equal(approveUnsubscribe ? "unsubscribe-digest" : "updated-digest", apply.ConfirmationDigest);
    }

    [Fact]
    public async Task ATodayItemThatFailsToRenderDoesNotHideTheOthers()
    {
        await using var context = CreateContext();
        context.Services.AddSingleton(new PaneViewManager([new FailingPane(), new TodayPaneView()]));

        var tab = Render(context);

        Assert.Contains("This card couldn't be shown.", tab.Find(".today-dashboard__side").TextContent);
        Assert.Equal(["today-needs-you-heading", "today-jobs-heading"], tab.FindAll(".today-dashboard__side h3").Select(heading => heading.Id));
        Assert.Single(tab.FindAll(".today-dashboard__main h3"));
    }

    [Fact]
    public async Task ExcludingACalendarIsOwnerScopedAndHidesItsEvents()
    {
        var calendars = new FakeCalendars(Account(
            ("work", "Work", [Event("Standup", 10, 11)]),
            ("home", "Home", [Event("Dentist", 14, 15)])));
        await using var context = CreateContext(calendars);
        var tab = Render(context);

        await ToggleSources(tab, "Sources");
        Assert.Equal("true", tab.Find(".today-sources-toggle").GetAttribute("aria-pressed"));
        await tab.InvokeAsync(() => tab.FindAll("label.calendar-inclusion input")[1].Change(false));

        Assert.Equal((OwnerId, "outlook-1", "home", false), Assert.Single(calendars.Inclusions));
        Assert.Contains("Calendar inclusion updated.", tab.Markup);
        await ToggleSources(tab, "Back to Today");
        Assert.Contains("Standup", tab.Markup);
        Assert.DoesNotContain("Dentist", tab.Markup);
    }

    [Fact]
    public async Task NeedsYouMarkHandledChangesOnlyTaylorOsStateForTheOwner()
    {
        var inbox = new FakeInbox(new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 2,
            [Message("a", "Contract to sign"), Message("b", "Reply to Bob")])));
        await using var context = CreateContext(inbox: inbox);
        var tab = Render(context);

        Assert.Contains("Contract to sign", tab.Markup);
        Assert.Contains("Alice Gmail", tab.Markup);

        await tab.InvokeAsync(() => tab.FindAll("button").First(button => button.TextContent.Trim() == "Mark handled").Click());

        Assert.Equal((OwnerId, "gmail-1", "a", true), Assert.Single(inbox.Handled));
        Assert.All(inbox.Reads, owner => Assert.Equal(OwnerId, owner));
        Assert.DoesNotContain("Contract to sign", tab.Markup);
        Assert.Contains("Reply to Bob", tab.Markup);
        Assert.Contains("Your mailbox was not changed.", tab.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task RefreshActionsQueueOwnerScopedJobsAndActiveJobsDisableThem()
    {
        var orchestrator = new FakeOrchestrator();
        var jobsChanged = 0;
        var inbox = new FakeInbox(new PaneInboxToday([Gmail], new(PaneInboxGroup.NeedsYou, 0, [])));
        await using var context = CreateContext(new FakeCalendars(Account(("work", "Work", []))), inbox, orchestrator);
        var paneContext = new PaneViewContext([], null, default, default,
            EventCallback.Factory.Create(this, () => jobsChanged++));
        var tab = Render(context, paneContext);
        await ToggleSources(tab, "Sources");

        await tab.InvokeAsync(() => Button(tab, "Refresh calendars").Click());
        await tab.InvokeAsync(() => Button(tab, "Refresh Inbox").Click());

        Assert.Equal(2, jobsChanged);
        Assert.Collection(orchestrator.Requests,
            queued => Assert.Equal((OwnerId, "Today", JobKind.SyncCalendar, "outlook-1"),
                (queued.OwnerId, queued.Request.Source, queued.Request.Kind, queued.Request.ConnectionAlias)),
            queued => Assert.Equal((OwnerId, "Today", JobKind.SyncInbox, "gmail-1"),
                (queued.OwnerId, queued.Request.Source, queued.Request.Kind, queued.Request.ConnectionAlias)));

        tab.Render(parameters => parameters.Add(p => p.Context, new PaneViewContext(
            [Job("cal", JobKind.SyncCalendar, "outlook-1", WorkItemStatus.Running),
                Job("inbox", JobKind.SyncInbox, "gmail-1", WorkItemStatus.Queued),
                Job("old", JobKind.SyncInbox, "gmail-1", WorkItemStatus.Completed)], null, default, default)));

        Assert.True(Button(tab, "Refresh calendars").HasAttribute("disabled"));
        Assert.True(Button(tab, "Refreshing Inbox…").HasAttribute("disabled"));
        await ToggleSources(tab, "Back to Today");
        Assert.Equal("2", tab.Find(".today-jobs .today-card__count").TextContent);
        var active = tab.Find(".today-jobs").TextContent;
        Assert.Contains("SyncCalendar — Running", active);
        Assert.Contains("SyncInbox — Queued", active);
        Assert.DoesNotContain("Completed", active);
    }

    [Fact]
    public async Task AnAgendaMissAfterARefreshShowsRefreshingAndQueuesOneRefreshPerKey()
    {
        var orchestrator = new FakeOrchestrator();
        var calendars = new FakeCalendars([Missing("refresh-1")]);
        await using var context = CreateContext(calendars, orchestrator: orchestrator);

        var tab = Render(context);
        tab.Render(parameters => parameters.Add(p => p.Context, new PaneViewContext([], null, default, default)));

        Assert.Contains("Refreshing…", tab.Markup);
        Assert.DoesNotContain("No saved events.", tab.Markup);
        var queued = Assert.Single(orchestrator.Requests);
        Assert.Equal((OwnerId, "refresh-1", JobKind.SyncCalendar, "outlook-1"),
            (queued.OwnerId, queued.Request.Id, queued.Request.Kind, queued.Request.ConnectionAlias));

        // A later refresh interval has a new key, so the pane queues again.
        calendars.Accounts = [Missing("refresh-2")];
        tab.Render(parameters => parameters.Add(p => p.Context, new PaneViewContext([], null, default, default)));
        Assert.Equal(["refresh-1", "refresh-2"], orchestrator.Requests.Select(r => r.Request.Id));
    }

    [Fact]
    public async Task AFailedBackgroundQueueIsRetriedOnTheNextLoad()
    {
        var orchestrator = new FakeOrchestrator { Failure = new InvalidOperationException("Unavailable.") };
        await using var context = CreateContext(new FakeCalendars([Missing("refresh-1")]), orchestrator: orchestrator);

        var tab = Render(context);
        Assert.Empty(orchestrator.Requests);

        tab.Render(parameters => parameters.Add(p => p.Context, new PaneViewContext([], null, default, default)));
        Assert.Equal("refresh-1", Assert.Single(orchestrator.Requests).Request.Id);
    }

    [Fact]
    public async Task AnAgendaMissThatNeedsReconnectAsksToReconnectWithoutQueueing()
    {
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeCalendars([Missing("refresh-1")]), orchestrator: orchestrator);

        var tab = Render(context, new PaneViewContext(
            [Job("cal", JobKind.SyncCalendar, "outlook-1", WorkItemStatus.Reconnect)], null, default, default));

        Assert.Contains("Reconnect this account in Accounts", tab.Markup);
        Assert.DoesNotContain("Refreshing…", tab.Markup);
        Assert.Empty(orchestrator.Requests);
    }

    [Fact]
    public async Task ADueAgendaStaysVisibleWhileOneBackgroundRefreshIsQueued()
    {
        var orchestrator = new FakeOrchestrator();
        var account = Account(("work", "Work", [Event("Standup", 10, 11)]))[0] with { RefreshKey = "refresh-1" };
        var never = new CalendarAccount("outlook-2", "Never synced", null, [], null);
        await using var context = CreateContext(new FakeCalendars([account, never]), orchestrator: orchestrator);

        var tab = Render(context);

        Assert.Contains("Standup", tab.Markup);
        Assert.Equal("outlook-1", Assert.Single(orchestrator.Requests).Request.ConnectionAlias);
    }

    [Fact]
    public async Task TransientFailuresAreReportedAsUnavailable()
    {
        await using var context = CreateContext(new FakeCalendars(null, new TimeoutException()),
            new FakeInbox(null, new TimeoutException()));

        var tab = Render(context);

        Assert.Contains("Calendar data is temporarily unavailable.", tab.Markup);
        Assert.Contains("Inbox data is temporarily unavailable.", tab.Markup);
        Assert.Contains("No active jobs.", tab.Markup);
    }

    private static BunitContext CreateContext(FakeCalendars? calendars = null, FakeInbox? inbox = null,
        FakeOrchestrator? orchestrator = null)
    {
        var context = new BunitContext();
        context.Services.AddSingleton<ICalendarPaneSource>(calendars ?? new FakeCalendars([]));
        context.Services.AddSingleton<ITodayPaneInbox>(inbox ?? new FakeInbox(new PaneInboxToday([], new(PaneInboxGroup.NeedsYou, 0, []))));
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator ?? new FakeOrchestrator());
        context.Services.AddSingleton<IPaneFailures, FakeFailures>();
        context.Services.AddSingleton<TimeProvider>(new FixedTime());
        context.Services.AddLogging();
        context.Services.TryAddSingleton(new PaneViewManager([new TodayPaneView()]));
        context.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        context.JSInterop.SetupModule(ModulePath).Setup<string>("getTimeZone").SetResult("UTC");
        return context;
    }

    private static IRenderedComponent<TodayTab> Render(BunitContext context, PaneViewContext? paneContext = null) =>
        context.Render<TodayTab>(parameters => parameters.Add(p => p.Context, paneContext ?? new PaneViewContext([], null, default, default)));

    private static Task ToggleSources(IRenderedComponent<TodayTab> tab, string text) =>
        tab.InvokeAsync(() => Button(tab, text).Click());

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<TodayTab> tab, string text) =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private static CalendarAccount[] Account(params (string Id, string Name, CalendarEvent[] Events)[] calendars) =>
        [new("outlook-1", "Alice Outlook", new CalendarSnapshot(Now.AddDays(-1), Now.AddDays(8),
            calendars.Select(c => new OutlookCalendar(c.Id, c.Name, c.Events)).ToArray()), [], Now.AddMinutes(-10))];

    private static CalendarAccount Missing(string refreshKey) =>
        new("outlook-1", "Alice Outlook", null, [], Now.AddHours(-2)) { RefreshKey = refreshKey };

    private static CalendarEvent Event(string title, double start, double end) =>
        new(title, null, title, Now.AddHours(start - 8), Now.AddHours(end - 8), null, null, "busy", "accepted", false);

    private static PaneInboxMessage Message(string id, string subject) =>
        new(Gmail.Alias, id, "sender@example.test", subject, Now.AddHours(-1), false, null, null, "Reply");

    private static WorkItemProgress Job(string id, JobKind kind, string alias, WorkItemStatus status) =>
        new(id, "Today", kind.ToString(), status, 0, status.ToString(), Now, [], [], kind, alias);

    private sealed class FakeCalendars(CalendarAccount[]? accounts, Exception? failure = null) : ICalendarPaneSource
    {
        public CalendarAccount[]? Accounts { get; set; } = accounts;
        public List<Guid> Reads { get; } = [];
        public List<(Guid, string, string, bool)> Inclusions { get; } = [];

        public Task<CalendarAccount[]> ReadAsync(Guid ownerId, CancellationToken ct)
        {
            Reads.Add(ownerId);
            return failure is null ? Task.FromResult(Accounts!) : Task.FromException<CalendarAccount[]>(failure);
        }

        public Task<bool> SetIncludedAsync(Guid ownerId, string alias, string calendarId, bool included, CancellationToken ct)
        {
            Inclusions.Add((ownerId, alias, calendarId, included));
            return Task.FromResult(true);
        }
    }

    private sealed class FakeInbox(PaneInboxToday? today, Exception? failure = null) : ITodayPaneInbox
    {
        private PaneInboxToday? _today = today;
        public List<Guid> Reads { get; } = [];
        public List<(Guid, string, string, bool)> Handled { get; } = [];

        public Task<PaneInboxToday> GetTodayAsync(Guid ownerId, CancellationToken ct)
        {
            Reads.Add(ownerId);
            return failure is null ? Task.FromResult(_today!) : Task.FromException<PaneInboxToday>(failure);
        }

        public Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct)
        {
            Handled.Add((ownerId, alias, messageId, handled));
            var remaining = _today!.NeedsYou.Messages.Where(m => m.MessageId != messageId).ToArray();
            _today = _today with { NeedsYou = _today.NeedsYou with { Messages = remaining, Total = remaining.Length } };
            return Task.FromResult(true);
        }
    }

    private sealed class FakeOrchestrator : IAgentOrchestratorService
    {
        public List<(Guid OwnerId, TabWorkRequest Request)> Requests { get; } = [];
        public Exception? Failure { get; set; }
        public Func<TabWorkRequest, string>? QueueResult { get; set; }

        public Task<WorkItemProgress> QueueAsync(Guid ownerId, TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            if (Failure is { } failure)
            {
                Failure = null;
                return Task.FromException<WorkItemProgress>(failure);
            }
            Requests.Add((ownerId, request));
            return Task.FromResult(new WorkItemProgress(QueueResult?.Invoke(request) ?? request.Id, request.Source, request.Title, WorkItemStatus.Queued, 0,
                "Queued", Now, [], [], request.Kind, request.ConnectionAlias));
        }

        public sealed class FakeBriefing : IInboxBriefingInputs
        {
            public List<(Guid, string, string)> Originals { get; } = [];

            public InboxBriefing Briefing { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now,
                [
                    new("needs", 1, "Finance", "Budget", BriefingSection.NeedsYou, BriefingSection.NeedsYou, "Sign budget.",
                        "You were asked to sign.", [new("Review budget")], false),
                    new("fyi", 1, "Store", "Order", BriefingSection.Fyi, BriefingSection.Fyi, "Shipped.", "", [], true),
                    new("junk", 1, "Deals", "Promo", BriefingSection.Junk, BriefingSection.Junk, "Sale.", "", [], true),
                    new("flyer", 1, "Store", "Flyer", BriefingSection.Junk, BriefingSection.Junk, "Flyer.", "", [], true)
                ], [new("Shipping", "The order is on its way.", ["fyi"])], 0);

            public PaneCleanupPlan Plan { get; private set; } = new(Guid.NewGuid(), "outlook-1", PaneCleanupStatus.Prepared, Now.AddMinutes(10),
                "digest", 0, [
                    new("f", "Store", "Order", "Move to Archive", 1, false, 0, 0, 0, 0),
                    new PaneCleanupGroup("j", "Deals", "Promo", "Move to Deleted Items", 1, false, 0, 0, 0, 0)
                        { Unsubscribe = new(1, 0, 0, 0, 0, 0, 0) },
                    new PaneCleanupGroup("u", "Store", "Flyer", "Move to Deleted Items", 1, false, 0, 0, 0, 0)
                        { Unsubscribe = new(0, 0, 0, 0, 0, 0, 0) }
                ]);

            public Task<IReadOnlyList<PaneInboxMailbox>> MailboxesAsync(Guid owner, CancellationToken ct) =>
                Task.FromResult<IReadOnlyList<PaneInboxMailbox>>([new("outlook-1", "Work", "Outlook", Now, null, false, false, true)]);

            public Task<InboxBriefing?> ReadAsync(Guid owner, string alias, CancellationToken ct) => Task.FromResult<InboxBriefing?>(Briefing);

            public Task<BriefingOriginal?> ReadOriginalAsync(Guid owner, string alias, BriefingMessage message, CancellationToken ct)
            {
                Originals.Add((owner, alias, message.Id));
                return Task.FromResult<BriefingOriginal?>(new("Synthetic <preview>", "https://outlook.office.com/mail/inbox/id/test"));
            }

            public Task<bool> UpdateAsync(Guid owner, string alias, Guid revision, BriefingEdit edit, CancellationToken ct) =>
                throw new NotSupportedException();

            public Task<PaneCleanupPlan?> ReadPlanAsync(Guid owner, string alias, Guid planId, CancellationToken ct) =>
                Task.FromResult<PaneCleanupPlan?>(Plan);

            public Task<PaneCleanupPlan?> SelectAsync(Guid owner, string alias, Guid planId, string key, bool selected, CancellationToken ct)
            {
                Assert.Equal((OwnerId, "outlook-1", Plan.Id, "j", false), (owner, alias, planId, key, selected));
                Plan = Plan with { Digest = "updated-digest", Groups = [Plan.Groups[0], Plan.Groups[1] with { Excluded = true }, Plan.Groups[2]] };
                return Task.FromResult<PaneCleanupPlan?>(Plan);
            }

            public Task<PaneCleanupPlan?> SetUnsubscribeSelectedAsync(Guid owner, string alias, Guid planId,
                string key, bool selected, CancellationToken ct)
            {
                Assert.Equal((OwnerId, "outlook-1", Plan.Id, "j", true), (owner, alias, planId, key, selected));
                var junk = Plan.Groups[1] with { Unsubscribe = Plan.Groups[1].Unsubscribe! with { Selected = 1 } };
                Plan = Plan with { Digest = "unsubscribe-digest", Groups = [Plan.Groups[0], junk, Plan.Groups[2]] };
                return Task.FromResult<PaneCleanupPlan?>(Plan);
            }
        }

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(Guid ownerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemProgress>>([]);

        public Task<WorkItemProgress?> GetByIdAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);

        public Task<bool> CancelAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public Task<WorkItemProgress?> RetryAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult<WorkItemProgress?>(null);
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

    private sealed class ContributingPane : IPaneView
    {
        public string Id => "contributing";
        public string Title => "Contributing";
        public string Icon => "+";
        public RenderFragment Render(PaneViewContext context) => _ => { };
        public IEnumerable<TodayItem> TodayItems => [TodayItem.For<ContributedItem>("contributed")];
    }

    private sealed class ContributedItem : PaneComponent
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "h3");
            builder.AddAttribute(1, "id", "contributed-item");
            builder.CloseElement();
        }
    }

    private sealed class FailingPane : IPaneView
    {
        public string Id => "failing";
        public string Title => "Failing";
        public string Icon => "!";
        public RenderFragment Render(PaneViewContext context) => _ => { };
        public IEnumerable<TodayItem> TodayItems => [TodayItem.For<FailingItem>("failing")];
    }

    private sealed class FailingItem : PaneComponent
    {
        protected override void OnInitialized() => throw new InvalidOperationException("Card failed.");
    }
}
