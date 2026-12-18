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

    private static WorkItemProgress Job(string id, JobKind kind, WorkItemStatus status) =>
        new(id, "Mail", id, status, 0, "", Now, [], [], kind, "work");

    private static BunitContext CreateContext(FakeSource source)
    {
        var context = new BunitContext();
        context.Services.AddSingleton<IMessagesPaneSource>(source);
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

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsSavedDataUnavailable(Exception exception) => false;
    }
}
