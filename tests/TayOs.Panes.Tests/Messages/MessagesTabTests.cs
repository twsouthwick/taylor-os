using System.Security.Claims;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Messages;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Messages;

[Trait("Category", "Unit")]
public sealed class MessagesTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OwnerWithoutConnectionsIsAskedToConnectAnAccount()
    {
        var source = new FakeSource(PaneMessages.Empty);
        await using var context = CreateContext(source);

        var tab = Render(context);

        Assert.Equal(OwnerId, Assert.Single(source.RequestedOwners));
        Assert.Contains("Connect Outlook or Gmail in Accounts", tab.Find("[data-state=no-account]").TextContent);
        Assert.Empty(tab.FindAll("[data-state=empty]"));
        Assert.Empty(tab.FindAll(".thread-card"));
    }

    [Fact]
    public async Task ConnectedOwnerWithNoRecentThreadsSeesTheWindowAndFreshness()
    {
        await using var context = CreateContext(new FakeSource(new([
            new("work", "Work mail", MessageSourceKind.Outlook, MessageConnectionState.Connected, Now.AddMinutes(-5)),
            new("home", "Personal mail", MessageSourceKind.Gmail, MessageConnectionState.Connected, null)
        ], [])));

        var tab = Render(context);

        Assert.Equal("No conversations in the last 7 days.", tab.Find("[data-state=empty]").TextContent);
        Assert.Collection(tab.FindAll(".messages-freshness li"),
            item => Assert.Equal(["Work mail (Outlook)", "Synced 5 minutes ago"], item.QuerySelectorAll("span").Select(Text)),
            item => Assert.Equal(["Personal mail (Gmail)", "Not synced yet"], item.QuerySelectorAll("span").Select(Text)));
        Assert.Empty(tab.FindAll("[data-state=reconnect]"));
        Assert.Empty(tab.FindAll("[data-state=no-account]"));
    }

    [Fact]
    public async Task ListsThreadFactsNewestFirstAndBadgesNeedsYou()
    {
        await using var context = CreateContext(new FakeSource(new(
            [new("work", "Work mail", MessageSourceKind.Outlook, MessageConnectionState.Connected, Now.AddHours(-1))],
            [
                new("mail.work.older", "work", MessageSourceKind.Outlook, "Older", 2, 3, Now.AddDays(-2), false),
                new("mail.work.newest", "work", MessageSourceKind.Outlook, "", 1, 1, Now.AddSeconds(-10), false),
                new("mail.work.needs", "work", MessageSourceKind.Outlook, "Budget review", 4, 12, Now.AddHours(-3), true)
            ])));

        var tab = Render(context);

        Assert.Collection(tab.FindAll(".thread-card"),
            card =>
            {
                Assert.Equal("(No subject)", card.QuerySelector("strong")?.TextContent);
                Assert.Null(card.QuerySelector(".needs-you"));
                Assert.Equal("1 participant · 1 message · just now", Text(card.QuerySelector(".thread-facts")!));
            },
            card =>
            {
                Assert.Equal("Budget review", card.QuerySelector("strong")?.TextContent);
                Assert.NotNull(card.QuerySelector(".needs-you"));
                Assert.Equal("Outlook · Work mail", card.QuerySelector(".thread-source")?.TextContent);
                Assert.Equal("4 participants · 12 messages · 3 hours ago", Text(card.QuerySelector(".thread-facts")!));
                Assert.Equal(Now.AddHours(-3).ToString("o"), card.QuerySelector("time")?.GetAttribute("datetime"));
            },
            card => Assert.Equal("2 participants · 3 messages · 2 days ago", Text(card.QuerySelector(".thread-facts")!)));
        Assert.Empty(tab.FindAll("[data-state=empty]"));
    }

    [Theory]
    [InlineData(MessageConnectionState.NeedsReconnect, "needs reconnecting")]
    [InlineData(MessageConnectionState.Disconnected, "is no longer connected")]
    public async Task ConnectionThatNeedsReconnectingIsCalledOutAndItsSavedThreadsStayListed(MessageConnectionState state, string reason)
    {
        await using var context = CreateContext(new FakeSource(new(
            [
                new("work", "Work mail", MessageSourceKind.Outlook, MessageConnectionState.Connected, Now.AddMinutes(-1)),
                new("home", "Personal mail", MessageSourceKind.Gmail, state, Now.AddDays(-3))
            ],
            [new("mail.home.a", "home", MessageSourceKind.Gmail, "Dinner", 2, 2, Now.AddDays(-4), false)])));

        var tab = Render(context);

        var notice = Text(Assert.Single(tab.FindAll("[data-state=reconnect]")));
        Assert.StartsWith($"Personal mail (Gmail) {reason}.", notice);
        Assert.Contains("Reconnect it in Accounts.", notice);
        Assert.Equal("Gmail · Personal mail", tab.Find(".thread-source").TextContent);
        Assert.Contains("Synced 3 days ago", tab.Find(".messages-freshness").TextContent);
    }

    [Fact]
    public async Task LoadFailureIsDistinctFromNoConversationsAndCanBeRetried()
    {
        var source = new FakeSource(PaneMessages.Empty, new TimeoutException());
        await using var context = CreateContext(source);

        var tab = Render(context);

        Assert.Equal("Conversations couldn't be loaded. Try again in a moment.", tab.Find("[data-state=load-failed]").TextContent);
        Assert.Empty(tab.FindAll("[data-state=no-account]"));
        Assert.Empty(tab.FindAll("[data-state=empty]"));

        source.Failure = null;
        source.Result = new([new("work", "Work mail", MessageSourceKind.Outlook, MessageConnectionState.Connected, Now)], []);
        await tab.Find("button").ClickAsync(new());

        Assert.Empty(tab.FindAll("[data-state=load-failed]"));
        Assert.NotNull(tab.Find("[data-state=empty]"));
        Assert.Equal(2, source.RequestedOwners.Count);
    }

    [Fact]
    public async Task ReloadsWhenAnInboxSyncOrClassificationJobChangesState()
    {
        var connection = new PaneMessageConnection("work", "Work mail", MessageSourceKind.Outlook, MessageConnectionState.Connected, Now.AddHours(-2));
        var source = new FakeSource(new([connection], []));
        await using var context = CreateContext(source);
        var sync = Job("sync", JobKind.SyncInbox, WorkItemStatus.Running);
        var tab = Render(context, [sync]);
        Assert.Single(source.RequestedOwners);

        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([sync, Job("news", JobKind.RefreshNews, WorkItemStatus.Completed)], null, default, default)));
        Assert.Single(source.RequestedOwners);

        source.Result = new([connection with { LastSyncedAtUtc = Now }],
            [new("mail.work.new", "work", MessageSourceKind.Outlook, "Fresh", 1, 1, Now, false)]);
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([sync with { Status = WorkItemStatus.Completed }], null, default, default)));

        Assert.Equal(2, source.RequestedOwners.Count);
        Assert.Equal("Fresh", tab.Find(".thread-card strong").TextContent);
        Assert.Contains("Synced just now", tab.Find(".messages-freshness").TextContent);

        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([Job("classify", JobKind.ClassifyMessages, WorkItemStatus.Queued)], null, default, default)));
        Assert.Equal(3, source.RequestedOwners.Count);
    }

    private static readonly PaneMessages OneThread = new(
        [new("work", "Work mail", MessageSourceKind.Outlook, MessageConnectionState.Connected, Now.AddMinutes(-5))],
        [new("mail.work.budget", "work", MessageSourceKind.Outlook, "Budget review", 2, 3, Now.AddHours(-1), true)]);

    private static readonly PaneMessageDigest SavedDigest = new(Now.AddHours(-2),
    [
        new("Work planning", [new("mail.work.budget", "Budget review", "Dana needs budget approval by Friday.", true, Now.AddHours(-1))]),
        new("Personal", [new("mail.home.dinner", "", "Alex proposes dinner.", false, Now.AddHours(-3))])
    ]);

    [Fact]
    public async Task TheSavedDigestIsLabeledAsGeneratedAndLinksEachSummaryToItsThread()
    {
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));

        var tab = Render(context);

        Assert.Contains("never sent", tab.Find(".messages-digest .copilot-disclosure").TextContent);
        var generated = tab.Find(".digest-generated");
        Assert.Equal("Generated by Copilot", generated.GetAttribute("aria-label"));
        Assert.Equal("Generated by Copilot · may be inaccurate", generated.QuerySelector(".generated-label")?.TextContent);
        Assert.Equal("Updated 2 hours ago", generated.QuerySelector(".digest-freshness")?.TextContent);
        Assert.Null(generated.Closest(".thread-list"));
        Assert.Equal(["Work planning", "Personal"], generated.QuerySelectorAll("h4").Select(Text));
        Assert.Collection(generated.QuerySelectorAll(".digest-thread"),
            item =>
            {
                Assert.Equal("#thread-mail.work.budget", item.QuerySelector("a")?.GetAttribute("href"));
                Assert.Equal("Budget review", item.QuerySelector("a")?.TextContent);
                Assert.NotNull(item.QuerySelector(".needs-you"));
                Assert.Equal("Dana needs budget approval by Friday.", item.QuerySelector(".digest-summary")?.TextContent);
            },
            item =>
            {
                Assert.Equal("(No subject)", item.QuerySelector("a")?.TextContent);
                Assert.Null(item.QuerySelector(".needs-you"));
            });
        Assert.Equal("thread-mail.work.budget", tab.Find(".thread-card").Id);
        Assert.Empty(tab.FindAll("[data-state^=digest-]"));
    }

    [Fact]
    public async Task OwnerWithoutADigestIsInvitedToRefresh()
    {
        await using var context = CreateContext(new FakeSource(OneThread));

        var tab = Render(context);

        Assert.Contains("No digest yet.", tab.Find("[data-state=digest-none]").TextContent);
        Assert.Empty(tab.FindAll(".digest-generated"));
    }

    [Fact]
    public async Task RefreshQueuesOneOwnerDigestJobAndFollowsItToCompletion()
    {
        var digest = new FakeDigest(null);
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeSource(OneThread), digest, orchestrator);
        var tab = Render(context);

        await tab.Find("button.refresh-digest").ClickAsync(new());

        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal((JobKind.DigestMessages, null, "messages"), (request.Kind, request.ConnectionAlias, request.Source));
        Assert.Equal("Queued for Copilot…", tab.Find("[data-state=digest-queued]").TextContent);
        Assert.True(tab.Find("button.refresh-digest").HasAttribute("disabled"));

        var queued = orchestrator.Queued!;
        tab.Render(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([queued with { Status = WorkItemStatus.Running }], null, default, default)));
        Assert.Equal("Building your digest with Copilot…", tab.Find("[data-state=digest-running]").TextContent);
        Assert.Single(digest.RequestedOwners);

        digest.Result = SavedDigest;
        tab.Render(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([queued with { Status = WorkItemStatus.Completed, UpdatedAt = Now.AddSeconds(5) }], null, default, default)));

        Assert.Equal(2, digest.RequestedOwners.Count);
        Assert.NotNull(tab.Find(".digest-generated"));
        Assert.False(tab.Find("button.refresh-digest").HasAttribute("disabled"));
        Assert.Empty(tab.FindAll("[data-state^=digest-]"));
    }

    [Theory]
    [InlineData(WorkItemStatus.Queued, "digest-queued", "Queued for Copilot… Your last digest is still shown.")]
    [InlineData(WorkItemStatus.Running, "digest-running", "Building your digest with Copilot… Your last digest is still shown.")]
    [InlineData(WorkItemStatus.Failed, "digest-failed", "The digest wasn't refreshed. Copilot returned an invalid result. Your last digest is still shown.")]
    [InlineData(WorkItemStatus.Reconnect, "digest-reconnect", "Copilot returned an invalid result. Reconnect your account in Accounts, then refresh the digest. Your last digest is still shown.")]
    public async Task TheLastDigestStaysVisibleWhileARefreshRunsOrFails(WorkItemStatus status, string state, string text)
    {
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var job = Job("digest", JobKind.DigestMessages, status) with { Message = "Copilot returned an invalid result.", ConnectionAlias = null };

        var tab = Render(context, [job]);

        Assert.Equal(text, Text(tab.Find($"[data-state={state}]")));
        Assert.Equal(2, tab.FindAll(".digest-thread").Count);
        Assert.Equal(status is WorkItemStatus.Queued or WorkItemStatus.Running, tab.Find("button.refresh-digest").HasAttribute("disabled"));
    }

    [Fact]
    public async Task TheQueuedRefreshIsForgottenOnceTheJobsListHasSeenIt()
    {
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(null), orchestrator);
        var tab = Render(context);
        await tab.Find("button.refresh-digest").ClickAsync(new());
        var queued = orchestrator.Queued!;
        tab.Render(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([queued with { Status = WorkItemStatus.Completed, UpdatedAt = Now.AddSeconds(5) }], null, default, default)));

        // The job later falls out of the recent jobs list.
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([], null, default, default)));

        Assert.Empty(tab.FindAll("[data-state=digest-queued]"));
        Assert.False(tab.Find("button.refresh-digest").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AFailedDigestReadIsRetriedOnTheNextUpdateAndKeepsTheLastDigest()
    {
        var digest = new FakeDigest(SavedDigest);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        var completed = Job("digest", JobKind.DigestMessages, WorkItemStatus.Completed) with { ConnectionAlias = null };

        digest.Failure = new TimeoutException();
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([completed], null, default, default)));
        Assert.Equal(2, digest.RequestedOwners.Count);
        Assert.Equal(2, tab.FindAll(".digest-thread").Count);
        Assert.Empty(tab.FindAll("[data-state=digest-load-failed]"));

        digest.Failure = null;
        digest.Result = SavedDigest with { Topics = [SavedDigest.Topics[0]] };
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([completed], null, default, default)));

        Assert.Equal(3, digest.RequestedOwners.Count);
        Assert.Single(tab.FindAll(".digest-thread"));
    }

    [Fact]
    public async Task ConversationsLeftOutOfTheDigestAreCounted()
    {
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest with { OmittedThreads = 12 }));

        var tab = Render(context);

        Assert.Equal("12 conversations aren't in this digest. A digest covers your most important and most recent conversations, up to a limit.",
            Text(tab.Find("[data-state=digest-omitted]")));
    }

    private static readonly PaneMessageDigest DigestWithActions = SavedDigest with
    {
        ActionItems =
        [
            new("a-recent", "mail.home.dinner", "", "Confirm dinner", PaneActionAssignee.Unknown, null, Now.AddMinutes(-10)),
            new("a-later", "mail.work.budget", "Budget review", "Send the slides", PaneActionAssignee.Other, new DateOnly(2026, 12, 21), Now.AddHours(-1)),
            new("a-soon", "mail.work.budget", "Budget review", "Approve the Q3 budget", PaneActionAssignee.Me, new DateOnly(2026, 12, 18), Now.AddHours(-1)),
            new("a-older", "mail.work.old", "Old thread", "Book the room", PaneActionAssignee.Me, null, Now.AddDays(-2))
        ]
    };

    [Fact]
    public async Task ActionItemsAreShownAboveTheSummariesByDueDateThenRecencyAndLabeledAsGenerated()
    {
        var source = new FakeSource(OneThread);
        source.Older.Add(new("mail.work.old", "work", MessageSourceKind.Outlook, "Old thread", 2, 2, Now.AddDays(-9), false));
        await using var context = CreateContext(source, new FakeDigest(DigestWithActions));

        var tab = Render(context);

        var section = tab.Find(".action-items");
        Assert.Equal("Action items", section.QuerySelector("h4")?.TextContent);
        Assert.Contains("Generated by Copilot", section.QuerySelector(".generated-label")?.TextContent);
        Assert.Contains("suggestions only", section.QuerySelector(".generated-label")?.TextContent);
        Assert.Contains("Nothing is sent", section.QuerySelector(".action-items-note")?.TextContent);
        // The section comes before the summaries.
        Assert.Equal(section, tab.FindAll(".action-items, .digest-generated")[0]);
        Assert.Null(section.Closest(".thread-list"));
        Assert.Equal(["Approve the Q3 budget", "Send the slides", "Confirm dinner", "Book the room"],
            section.QuerySelectorAll(".action-text").Select(Text));
        Assert.Collection(section.QuerySelectorAll(".action-item"),
            item =>
            {
                Assert.Equal("Asked of you · Due Fri, Dec 18, 2026", Text(item.QuerySelector(".action-facts")!));
                Assert.Equal("2026-12-18", item.QuerySelector("time")?.GetAttribute("datetime"));
                Assert.Equal("#thread-mail.work.budget", item.QuerySelector("a")?.GetAttribute("href"));
                Assert.Equal("Budget review", item.QuerySelector("a")?.TextContent);
            },
            item => Assert.Equal("Asked of someone else · Due Mon, Dec 21, 2026", Text(item.QuerySelector(".action-facts")!)),
            item =>
            {
                Assert.Equal("Who it's asked of isn't stated · No due date stated", Text(item.QuerySelector(".action-facts")!));
                Assert.Equal("(No subject)", item.QuerySelector("a")?.TextContent);
                // A conversation that's no longer synced links to its digest entry instead.
                Assert.Equal("#digest-thread-mail.home.dinner", item.QuerySelector("a")?.GetAttribute("href"));
            },
            item => Assert.Equal("#thread-mail.work.old", item.QuerySelector("a")?.GetAttribute("href")));
        // Every link resolves to an element on the page.
        Assert.All(tab.FindAll(".action-item a, .digest-thread a"),
            link => Assert.NotNull(tab.Find($"[id='{Uri.UnescapeDataString(link.GetAttribute("href")![1..])}']")));
        // A digest thread outside the recent list gets its own card.
        Assert.Equal(["mail.home.dinner", "mail.work.old"], Assert.Single(source.ReadKeys));
        Assert.Equal("thread-mail.work.old", Assert.Single(tab.FindAll(".older-threads .thread-card")).Id);
    }

    [Fact]
    public async Task DigestThreadsBeyondTheRecentListGetCardsSoTheirLinksResolve()
    {
        // The recent list shows at most 50 conversations; the digest covers up to 100.
        var recent = Enumerable.Range(1, 50).Select(i => new PaneMessageThread($"mail.work.r{i}", "work", MessageSourceKind.Outlook,
            $"Recent {i}", 1, 1, Now.AddMinutes(-i), false)).ToArray();
        var beyond = new PaneMessageThread("mail.work.r51", "work", MessageSourceKind.Outlook, "Recent 51", 3, 4, Now.AddHours(-2), false);
        var source = new FakeSource(new(OneThread.Connections, recent));
        source.Older.Add(beyond);
        await using var context = CreateContext(source, new FakeDigest(new(Now, [new("Work", [
            new(recent[0].Key, "Recent 1", "First.", false, recent[0].LatestActivity),
            new(beyond.Key, "Recent 51", "Fifty-first.", false, beyond.LatestActivity)])])
        {
            ActionItems = [new("a51", beyond.Key, "Recent 51", "Reply to the fifty-first", PaneActionAssignee.Me, null, beyond.LatestActivity)]
        }));

        var tab = Render(context);

        Assert.Equal([beyond.Key], Assert.Single(source.ReadKeys));
        var card = tab.Find(".older-threads .thread-card");
        Assert.Equal(("thread-mail.work.r51", "3 participants · 4 messages · 2 hours ago"), (card.Id, Text(card.QuerySelector(".thread-facts")!)));
        Assert.Equal("#thread-mail.work.r51", tab.Find(".action-item a").GetAttribute("href"));
        Assert.Equal(["#thread-mail.work.r1", "#thread-mail.work.r51"], tab.FindAll(".digest-thread a").Select(link => link.GetAttribute("href")!));
        Assert.Equal(50, tab.FindAll(".thread-list:not(.older-threads) .thread-card").Count);
    }

    [Fact]
    public async Task DoneAndDismissAreSavedForTheOwnerAndCanBeUndone()
    {
        var digest = new FakeDigest(DigestWithActions);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);

        await tab.Find(".action-item button.action-done").ClickAsync(new());

        Assert.Equal((OwnerId, "a-soon", PaneActionItemState.Done), Assert.Single(digest.Marks));
        // A done item moves after the open ones and is marked done.
        var done = tab.FindAll(".action-item")[^1];
        Assert.Equal(("done", "Approve the Q3 budget"), (done.GetAttribute("data-state"), done.QuerySelector(".action-text")?.TextContent));
        Assert.Null(done.QuerySelector("button.action-done"));

        await tab.Find(".action-item[data-state=done] button.action-undo").ClickAsync(new());
        Assert.Equal(("a-soon", PaneActionItemState.Open), (digest.Marks[^1].Key, digest.Marks[^1].State));
        Assert.Equal("Approve the Q3 budget", tab.Find(".action-item .action-text").TextContent);

        await tab.Find(".action-item button.action-dismiss").ClickAsync(new());
        Assert.Equal(("a-soon", PaneActionItemState.Dismissed), (digest.Marks[^1].Key, digest.Marks[^1].State));
        Assert.DoesNotContain("Approve the Q3 budget", tab.FindAll(".action-item-list > .action-item[data-state=open] .action-text").Select(Text));
        var dismissed = tab.Find(".dismissed-actions");
        Assert.Equal("1 dismissed item", dismissed.QuerySelector("summary")?.TextContent);
        Assert.Equal("Approve the Q3 budget", dismissed.QuerySelector(".action-text")?.TextContent);
        // A dismissed item still links to its thread.
        Assert.Equal(("#thread-mail.work.budget", "Budget review"),
            (dismissed.QuerySelector("a")?.GetAttribute("href"), dismissed.QuerySelector("a")?.TextContent));

        await tab.Find(".dismissed-actions button.action-restore").ClickAsync(new());
        Assert.Equal(("a-soon", PaneActionItemState.Open), (digest.Marks[^1].Key, digest.Marks[^1].State));
        Assert.Empty(tab.FindAll(".dismissed-actions"));
        Assert.Equal(4, digest.Marks.Count);
        // Marks never queue work.
        Assert.Single(digest.RequestedOwners);
    }

    [Fact]
    public async Task SavedMarksAreShownAndAFailedOrStaleMarkIsReported()
    {
        var digest = new FakeDigest(DigestWithActions with
        {
            ActionItems = [.. DigestWithActions.ActionItems.Select(item => item.Key switch
            {
                "a-soon" => item with { State = PaneActionItemState.Done },
                "a-older" => item with { State = PaneActionItemState.Dismissed },
                _ => item
            })]
        });
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);

        Assert.Equal(["open", "open", "done"], tab.FindAll(".action-item-list > .action-item").Take(3).Select(item => item.GetAttribute("data-state")!));
        Assert.Equal("1 dismissed item", tab.Find(".dismissed-actions summary").TextContent);

        digest.MarkFailure = new TimeoutException();
        await tab.Find(".action-item button.action-done").ClickAsync(new());
        Assert.Equal("That change couldn't be saved. Try again in a moment.", tab.Find("[data-state=action-notice]").TextContent);
        Assert.Equal("open", tab.Find(".action-item").GetAttribute("data-state"));

        digest.MarkFailure = null;
        digest.MarkResult = false;
        await tab.Find(".action-item button.action-done").ClickAsync(new());
        Assert.Equal("That action item is no longer in your digest.", tab.Find("[data-state=action-notice]").TextContent);
        Assert.Equal(2, digest.RequestedOwners.Count);
    }

    [Fact]
    public async Task ADigestWithOnlyDismissedItemsSaysNoneAreOpen()
    {
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest with
        {
            ActionItems = [new("a", "mail.work.budget", "Budget review", "Approve", PaneActionAssignee.Me, null, Now, PaneActionItemState.Dismissed)]
        }));

        var tab = Render(context);

        Assert.Equal("No open action items.", tab.Find("[data-state=action-items-empty]").TextContent);
        Assert.Empty(tab.FindAll(".action-items > .action-item-list"));
    }

    [Fact]
    public async Task ADigestWithoutActionItemsHasNoSection()
    {
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));

        Assert.Empty(Render(context).FindAll(".action-items"));
    }

    private static WorkItemProgress Job(string id, JobKind kind, WorkItemStatus status) =>
        new(id, "Mail", id, status, 0, "", Now, [], [], kind, "work");

    private static BunitContext CreateContext(FakeSource source, FakeDigest? digest = null, FakeOrchestrator? orchestrator = null)
    {
        var context = new BunitContext();
        context.Services.AddSingleton<IMessagesPaneSource>(source);
        context.Services.AddSingleton<IMessagesPaneDigest>(digest ?? new FakeDigest(null));
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator ?? new FakeOrchestrator());
        context.Services.AddSingleton<IPaneFailures, FakeFailures>();
        context.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        context.Services.AddLogging();
        context.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        return context;
    }

    private static IRenderedComponent<MessagesTab> Render(BunitContext context, IReadOnlyList<WorkItemProgress>? jobs = null) =>
        context.Render<MessagesTab>(parameters => parameters.Add(t => t.Context, new PaneViewContext(jobs ?? [], null, default, default)));

    private static string Text(AngleSharp.Dom.IElement element) =>
        string.Join(' ', element.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private sealed class FakeSource(PaneMessages result, Exception? failure = null) : IMessagesPaneSource
    {
        public PaneMessages Result { get; set; } = result;
        public Exception? Failure { get; set; } = failure;
        public List<Guid> RequestedOwners { get; } = [];
        public TimeSpan ActiveWithin => MessageThreadLimits.DefaultActiveWithin;

        public List<PaneMessageThread> Older { get; } = [];
        public List<IReadOnlyCollection<string>> ReadKeys { get; } = [];

        public Task<PaneMessages> ListRecentAsync(Guid ownerId, CancellationToken ct)
        {
            RequestedOwners.Add(ownerId);
            return Failure is not null ? Task.FromException<PaneMessages>(Failure) : Task.FromResult(Result);
        }

        public Task<IReadOnlyList<PaneMessageThread>> ReadThreadsAsync(Guid ownerId, IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            Assert.Equal(OwnerId, ownerId);
            ReadKeys.Add([.. keys.Order(StringComparer.Ordinal)]);
            return Task.FromResult<IReadOnlyList<PaneMessageThread>>([.. Older.Where(thread => keys.Contains(thread.Key))]);
        }
    }

    private sealed class FakeDigest(PaneMessageDigest? result) : IMessagesPaneDigest
    {
        public PaneMessageDigest? Result { get; set; } = result;
        public Exception? Failure { get; set; }
        public List<Guid> RequestedOwners { get; } = [];

        public List<(Guid Owner, string Key, PaneActionItemState State)> Marks { get; } = [];
        public bool MarkResult { get; set; } = true;
        public Exception? MarkFailure { get; set; }

        public Task<PaneMessageDigest?> ReadAsync(Guid ownerId, CancellationToken ct)
        {
            RequestedOwners.Add(ownerId);
            return Failure is not null ? Task.FromException<PaneMessageDigest?>(Failure) : Task.FromResult(Result);
        }

        public Task<bool> SetActionItemStateAsync(Guid ownerId, string itemKey, PaneActionItemState state, CancellationToken ct)
        {
            if (MarkFailure is not null)
            {
                return Task.FromException<bool>(MarkFailure);
            }

            Marks.Add((ownerId, itemKey, state));
            return Task.FromResult(MarkResult);
        }
    }

    private sealed class FakeOrchestrator : IAgentOrchestratorService
    {
        public List<(Guid Owner, TabWorkRequest Request)> Requests { get; } = [];
        public WorkItemProgress? Queued { get; private set; }

        public Task<WorkItemProgress> QueueAsync(Guid ownerId, TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add((ownerId, request));
            Queued = new WorkItemProgress("digest-job", request.Source, request.Title, WorkItemStatus.Queued, 0, "", Now, [], [],
                request.Kind);
            return Task.FromResult(Queued);
        }

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(Guid ownerId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkItemProgress?> GetByIdAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> CancelAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkItemProgress?> RetryAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsSavedDataUnavailable(Exception exception) => false;
    }
}
