using System.Security.Claims;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Messages;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Messages.Tests;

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

        public Task<PaneMessages> ListRecentAsync(Guid ownerId, CancellationToken ct)
        {
            RequestedOwners.Add(ownerId);
            return Failure is not null ? Task.FromException<PaneMessages>(Failure) : Task.FromResult(Result);
        }
    }

    private sealed class FakeDigest(PaneMessageDigest? result) : IMessagesPaneDigest
    {
        public PaneMessageDigest? Result { get; set; } = result;
        public Exception? Failure { get; set; }
        public List<Guid> RequestedOwners { get; } = [];

        public Task<PaneMessageDigest?> ReadAsync(Guid ownerId, CancellationToken ct)
        {
            RequestedOwners.Add(ownerId);
            return Failure is not null ? Task.FromException<PaneMessageDigest?>(Failure) : Task.FromResult(Result);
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
