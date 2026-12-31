using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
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
        // Arrange
        var source = new FakeSource(PaneMessages.Empty);
        await using var context = CreateContext(source);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal(OwnerId, Assert.Single(source.RequestedOwners));
        Assert.Equal("./connections/accounts/add?intent=messages&returnTo=messages", tab.Find("[data-state=no-account] a").GetAttribute("href"));
        Assert.Empty(tab.FindAll("[data-state=empty]"));
        Assert.Empty(tab.FindAll(".thread-row"));
        Assert.Empty(tab.RegionControlIds(PaneRegion.Rail));
        Assert.Empty(tab.FindAll("nav[aria-label='Messages navigation']"));
        Assert.Empty(tab.FindAll("button.refresh-digest"));
    }

    [Fact]
    public async Task ConnectedOwnerWithNoRecentThreadsSeesTheWindowAndFreshness()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(new([
            new("work", "Work mail", new MessageSourceKind("Outlook"), MessageConnectionState.Connected, Now.AddMinutes(-5)),
            new("home", "Personal mail", new MessageSourceKind("Gmail"), MessageConnectionState.Connected, null)
        ], [])));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("No conversations in the last 7 days.", Text(tab.Find("[data-state=empty]")));
        Assert.NotNull(tab.Find("nav[aria-label='Messages navigation'] .messages-freshness"));
        Assert.Collection(tab.FindAll(".messages-freshness li"),
            item => Assert.Equal(["Work mail (Outlook)", "Synced 5 minutes ago"], item.QuerySelectorAll("span").Select(Text)),
            item => Assert.Equal(["Personal mail (Gmail)", "Not synced yet"], item.QuerySelectorAll("span").Select(Text)));
        Assert.Empty(tab.FindAll("[data-state=reconnect]"));
        Assert.Empty(tab.FindAll("[data-state=no-account]"));
        Assert.Contains("Select a conversation", tab.Find("[data-state=no-selection]").TextContent);
    }

    [Fact]
    public async Task ThreadsListTheirFactsNewestFirstAndTheBadgeCountsThreadsThatNeedYou()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(Three));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("1 need you", tab.Shell().Badge);
        Assert.Collection(tab.FindAll(".thread-row"),
            row =>
            {
                Assert.Equal("(No subject)", row.QuerySelector(".thread-row__subject")?.TextContent);
                Assert.Null(row.QuerySelector(".status-chip"));
                Assert.Equal("1 participant · 1 message · just now", Text(row.QuerySelector(".thread-facts")!));
            },
            row =>
            {
                Assert.Equal("Budget review", row.QuerySelector(".thread-row__subject")?.TextContent);
                Assert.Equal("Needs you", row.QuerySelector(".status-chip")?.TextContent);
                Assert.Equal("Outlook · Work mail", row.QuerySelector(".thread-source")?.TextContent);
                Assert.Equal("4 participants · 12 messages · 3 hours ago", Text(row.QuerySelector(".thread-facts")!));
                Assert.Equal(Now.AddHours(-3).ToString("o"), row.QuerySelector("time")?.GetAttribute("datetime"));
            },
            row => Assert.Equal("2 participants · 3 messages · 2 days ago", Text(row.QuerySelector(".thread-facts")!)));
        Assert.Empty(tab.FindAll("[data-state=empty]"));
    }

    [Fact]
    public async Task NeedsYouFiltersTheListToThreadsThatNeedYou()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(Three));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Needs you");

        // Assert
        Assert.Equal("Messages", tab.Find("[role=toolbar] h2").TextContent);
        Assert.Equal(PaneRegion.Rail, tab.RegionOf("message-views"));
        Assert.NotNull(tab.Find("nav[aria-label='Messages navigation']"));
        Assert.Equal(PaneRegion.Main, tab.RegionOf("conversation-list-NeedsYou"));
        Assert.Equal("Budget review", Assert.Single(tab.FindAll(".thread-row")).QuerySelector(".thread-row__subject")?.TextContent);
    }

    [Fact]
    public async Task SelectingAThreadShowsItsFacts()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(Three));
        var tab = Render(context);
        await Navigate(tab, "Needs you");

        // Act
        await tab.Find(".thread-row").ClickAsync(new());

        // Assert
        Assert.Equal("true", tab.Find(".thread-row").GetAttribute("aria-current"));
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("conversation-detail"));
        var detail = tab.DetailArticle();
        Assert.Equal("Budget review", tab.DetailHeading().TextContent);
        Assert.Equal("Outlook · Work mail", detail.QuerySelector(".thread-source")?.TextContent);
        Assert.Contains("isn't in your digest", detail.TextContent);
    }

    [Fact]
    public async Task DigestViewHasNoConversationDetail()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(Three));
        var tab = Render(context);
        await tab.FindAll(".thread-row")[1].ClickAsync(new());

        // Act
        await Navigate(tab, "Digest");

        // Assert
        Assert.Empty(tab.RegionControlIds(PaneRegion.Detail));
        Assert.Empty(tab.FindAll("article[aria-label]"));
    }

    [Fact]
    public async Task ReturningToRecentKeepsTheSelectedThread()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(Three));
        var tab = Render(context);
        await tab.FindAll(".thread-row")[1].ClickAsync(new());
        await Navigate(tab, "Digest");

        // Act
        await Navigate(tab, "Recent");

        // Assert
        Assert.Equal("Budget review", tab.Find(".thread-row[aria-current=true] .thread-row__subject").TextContent);
    }

    [Fact]
    public async Task SelectingAThreadShowsSavedTextInOrderAndLabelsPreviewFallbacks()
    {
        // Arrange
        var source = new FakeSource(Three);
        source.Messages["mail.work.needs"] =
        [
            new("Dana", Now.AddHours(-5), false, "Preview one", PaneMessageBodyState.Saved, "Line one\n<b>not bold</b>"),
            new("Alice", Now.AddHours(-4), true, "Preview two", PaneMessageBodyState.Saved, "", false),
            new("Dana", Now.AddHours(-3), false, "Preview three", PaneMessageBodyState.Failed),
            new("Dana", Now.AddHours(-2), false, "Preview four", PaneMessageBodyState.Pending),
            new("Dana", Now.AddHours(-1), false, "Preview five", PaneMessageBodyState.Saved, "Long start", BodyTruncated: true),
        ];
        await using var context = CreateContext(source);
        var tab = Render(context);

        // Act
        await tab.FindAll(".thread-row")[1].ClickAsync(new());

        // Assert
        Assert.Equal(["mail.work.needs"], source.MessageReads);
        var messages = tab.DetailArticle().QuerySelectorAll(".thread-message");
        Assert.Equal(["Dana", "You", "Dana", "Dana", "Dana"], messages.Select(m => m.QuerySelector(".thread-message__sender")!.TextContent));
        Assert.Equal("Line one\n<b>not bold</b>", messages[0].QuerySelector(".thread-message__body")!.TextContent);
        Assert.Empty(messages[0].QuerySelectorAll("b"));
        Assert.Contains("thread-message--sent", messages[1].ClassName);
        Assert.Equal("This message has no text.", messages[1].QuerySelector(".thread-message__label")!.TextContent);
        Assert.Equal(["The full text couldn't be read. Showing a preview.", "Preview three"],
            [messages[2].QuerySelector(".thread-message__label")!.TextContent, messages[2].QuerySelector(".thread-message__body--preview")!.TextContent]);
        Assert.Equal("Full text not saved yet. Showing a preview.", messages[3].QuerySelector(".thread-message__label")!.TextContent);
        Assert.Equal("Only the start of this long message was saved.", messages[4].QuerySelector(".thread-message__label")!.TextContent);
        Assert.Contains("Older mail and other folders aren't included", tab.DetailArticle().TextContent);
    }

    [Theory]
    [InlineData(MessageConnectionState.NeedsReconnect, "needs reconnecting")]
    [InlineData(MessageConnectionState.Disconnected, "is no longer connected")]
    public async Task ConnectionThatNeedsReconnectingIsCalledOutAndItsSavedThreadsStayListed(MessageConnectionState state, string reason)
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(new(
            [
                new("work", "Work mail", new MessageSourceKind("Outlook"), MessageConnectionState.Connected, Now.AddMinutes(-1)),
                new("home", "Personal mail", new MessageSourceKind("Gmail"), state, Now.AddDays(-3))
            ],
            [new("mail.home.a", "home", new MessageSourceKind("Gmail"), "Dinner", 2, 2, Now.AddDays(-4), false)])));

        // Act
        var tab = Render(context);

        // Assert
        var notice = Text(Assert.Single(tab.FindAll("[data-state=reconnect]")));
        Assert.StartsWith($"Personal mail (Gmail) {reason}.", notice);
        Assert.Contains("Reconnect it in Accounts.", notice);
        Assert.Equal("Gmail · Personal mail", tab.Find(".thread-source").TextContent);
        Assert.Contains("Synced 3 days ago", tab.Find(".messages-freshness").TextContent);
    }

    [Fact]
    public async Task LoadFailureIsDistinctFromNoConversations()
    {
        // Arrange
        var source = new FakeSource(PaneMessages.Empty, new TimeoutException());
        await using var context = CreateContext(source);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("Conversations couldn't be loaded. Try again in a moment.", tab.Find("[data-state=load-failed] p").TextContent);
        Assert.Empty(tab.FindAll("[data-state=no-account]"));
        Assert.Empty(tab.FindAll("[data-state=empty]"));
    }

    [Fact]
    public async Task LoadFailureCanBeRetried()
    {
        // Arrange
        var source = new FakeSource(PaneMessages.Empty, new TimeoutException());
        await using var context = CreateContext(source);
        var tab = Render(context);
        source.Failure = null;
        source.Result = new([new("work", "Work mail", new MessageSourceKind("Outlook"), MessageConnectionState.Connected, Now)], []);

        // Act
        await Button(tab, "Try again").ClickAsync(new());

        // Assert
        Assert.Empty(tab.FindAll("[data-state=load-failed]"));
        Assert.NotNull(tab.Find("[data-state=empty]"));
        Assert.Equal(2, source.RequestedOwners.Count);
    }

    [Fact]
    public async Task AnUnchangedSyncJobOrAnotherModulesJobDoesNotReload()
    {
        // Arrange
        var source = new FakeSource(new([SyncConnection], []));
        await using var context = CreateContext(source);
        var sync = Job("sync", MailJobKinds.SyncInbox, WorkItemStatus.Running);
        var tab = Render(context, [sync]);

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([sync, Job("news", NewsJobKinds.RefreshNews, WorkItemStatus.Completed)], null, default, default)));

        // Assert
        Assert.Single(source.RequestedOwners);
    }

    [Fact]
    public async Task ReloadsWhenAnInboxSyncOrClassificationJobChangesState()
    {
        // Arrange
        var source = new FakeSource(new([SyncConnection], []));
        await using var context = CreateContext(source);
        var sync = Job("sync", MailJobKinds.SyncInbox, WorkItemStatus.Running);
        var tab = Render(context, [sync]);
        source.Result = new([SyncConnection with { LastSyncedAtUtc = Now }],
            [new("mail.work.new", "work", new MessageSourceKind("Outlook"), "Fresh", 1, 1, Now, false)]);

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([sync with { Status = WorkItemStatus.Completed }], null, default, default)));

        // Assert
        Assert.Equal(2, source.RequestedOwners.Count);
        Assert.Equal("Fresh", tab.Find(".thread-row__subject").TextContent);
        Assert.Contains("Synced just now", tab.Find(".messages-freshness").TextContent);
    }

    [Fact]
    public async Task ReloadsWhenAClassificationJobIsQueued()
    {
        // Arrange
        var source = new FakeSource(new([SyncConnection], []));
        await using var context = CreateContext(source);
        var tab = Render(context, [Job("sync", MailJobKinds.SyncInbox, WorkItemStatus.Completed)]);

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([Job("classify", MailJobKinds.ClassifyMessages, WorkItemStatus.Queued)], null, default, default)));

        // Assert
        Assert.Equal(2, source.RequestedOwners.Count);
    }

    private static readonly PaneMessageConnection SyncConnection =
        new("work", "Work mail", new MessageSourceKind("Outlook"), MessageConnectionState.Connected, Now.AddHours(-2));

    private static readonly PaneMessages Three = new(
        [new("work", "Work mail", new MessageSourceKind("Outlook"), MessageConnectionState.Connected, Now.AddHours(-1))],
        [
            new("mail.work.older", "work", new MessageSourceKind("Outlook"), "Older", 2, 3, Now.AddDays(-2), false),
            new("mail.work.newest", "work", new MessageSourceKind("Outlook"), "", 1, 1, Now.AddSeconds(-10), false),
            new("mail.work.needs", "work", new MessageSourceKind("Outlook"), "Budget review", 4, 12, Now.AddHours(-3), true)
        ]);

    private static readonly PaneMessages OneThread = new(
        [new("work", "Work mail", new MessageSourceKind("Outlook"), MessageConnectionState.Connected, Now.AddMinutes(-5))],
        [new("mail.work.budget", "work", new MessageSourceKind("Outlook"), "Budget review", 2, 3, Now.AddHours(-1), true)]);

    private static readonly PaneMessageDigest SavedDigest = new(Now.AddHours(-2),
    [
        new("Work planning", [new("mail.work.budget", "Budget review", "Dana needs budget approval by Friday.", true, Now.AddHours(-1))]),
        new("Personal", [new("mail.home.dinner", "", "Alex proposes dinner.", false, Now.AddHours(-3))])
    ]);

    [Theory]
    [InlineData("Digest")]
    [InlineData("Action items")]
    public async Task AChatConversationRendersItsDigestSummaryAndAction(string view)
    {
        // Arrange
        const string key = "chat.release.checklist";
        const string subject = "Release checklist";
        var chat = new MessageSourceKind("Test chat");
        var activity = Now.AddHours(-1);
        var source = new FakeSource(new(
            [new("release", "Release room", chat, MessageConnectionState.Connected, Now.AddMinutes(-3))],
            [new(key, "release", chat, subject, 1, 1, activity, true)]));
        var digest = new PaneMessageDigest(Now,
            [new("Release", [new(key, subject, "A checklist is requested.", true, activity)])])
        {
            ActionItems = [new("checklist", key, subject, "Post the checklist", PaneActionAssignee.Me, new DateOnly(2026, 12, 18), activity)]
        };
        await using var context = CreateContext(source, new FakeDigest(digest));
        var tab = Render(context);

        // Act
        await Navigate(tab, view);

        // Assert
        Assert.Contains("Release room (Test chat)", tab.Find(".messages-freshness").TextContent);
        if (view == "Digest")
        {
            Assert.Equal("Release", tab.Find(".digest-topic h4").TextContent);
            Assert.Equal("A checklist is requested.", tab.Find(".digest-summary").TextContent);
            Assert.Equal(subject, tab.Find("button.digest-thread__open").TextContent);
        }
        else
        {
            var item = tab.Find(".action-item");
            Assert.Equal("Post the checklist", item.QuerySelector(".action-text")?.TextContent);
            Assert.Equal("2026-12-18", item.QuerySelector("time")?.GetAttribute("datetime"));
            Assert.Equal(subject, item.QuerySelector("button.action-thread")?.TextContent);
        }
    }

    [Fact]
    public async Task TheRailCountsSavedDigestTopicsAndDisclosesThatNothingIsSent()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("never sent", tab.Find("nav[aria-label='Messages navigation'] .copilot-disclosure").TextContent);
        Assert.Equal("2", tab.RailItem("Digest").RailCount());
    }

    [Fact]
    public async Task TheSavedDigestIsLabeledAsGeneratedAndLinksOnlySyncedThreads()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Digest");

        // Assert
        var output = tab.Find(".copilot-output");
        Assert.Equal(PaneRegion.Main, tab.RegionOf("digest-topics"));
        var digestCard = tab.Find("[aria-labelledby=messages-digest-title]");
        Assert.NotNull(digestCard.QuerySelector(".copilot-output"));
        Assert.NotNull(digestCard.QuerySelector("button.refresh-digest"));
        Assert.Equal("Generated by Copilot", output.GetAttribute("aria-label"));
        Assert.Equal("Generated by Copilot · may be inaccurate", output.QuerySelector(".generated-label")?.TextContent);
        Assert.Equal("Updated 2 hours ago", output.QuerySelector(".digest-freshness")?.TextContent);
        Assert.Null(output.Closest(".thread-list"));
        Assert.Equal(["Work planning", "Personal"], output.QuerySelectorAll("h4").Select(Text));
        Assert.Collection(output.QuerySelectorAll(".digest-thread"),
            item =>
            {
                Assert.Equal("Budget review", item.QuerySelector("button.digest-thread__open")?.TextContent);
                Assert.Equal("Needs you", item.QuerySelector(".status-chip")?.TextContent);
                Assert.Equal("Dana needs budget approval by Friday.", item.QuerySelector(".digest-summary")?.TextContent);
            },
            item =>
            {
                // A conversation that's no longer synced has no conversation to open.
                Assert.Null(item.QuerySelector("button"));
                Assert.Equal("(No subject)", item.QuerySelector(".digest-thread__subject")?.TextContent);
            });
        Assert.Empty(tab.FindAll("[data-state^=digest-]"));
    }

    [Fact]
    public async Task OpeningADigestThreadSelectsItInRecentConversations()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var tab = Render(context);
        await Navigate(tab, "Digest");

        // Act
        await tab.Find("button.digest-thread__open").ClickAsync(new());

        // Assert
        Assert.Equal("Recent", tab.SelectedRailItem().RailText());
        Assert.Equal("true", tab.Find(".thread-row").GetAttribute("aria-current"));
        Assert.Equal("Budget review", tab.DetailHeading().TextContent);
        Assert.Equal("Dana needs budget approval by Friday.", tab.DetailArticle().QuerySelector(".copilot-output .digest-summary")?.TextContent);
    }

    [Fact]
    public async Task OpeningADigestThreadShowsItsDetailWithAWayBackToRecentConversations()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var tab = Render(context);
        await Navigate(tab, "Digest");

        // Act
        await tab.Find("button.digest-thread__open").ClickAsync(new());

        // Assert
        var shell = tab.Shell();
        Assert.True(shell.DetailRequest > 0);
        Assert.Equal("Back to conversations", shell.BackLabel);
        Assert.Equal("Recent", shell.RailSummary);
        Assert.Equal("Budget review", tab.DetailHeading().TextContent);
        Assert.Contains("Budget review", tab.Find(".thread-row[aria-current=true]").TextContent);
        Assert.Empty(tab.FindAll("button.refresh-digest"));
    }

    [Theory]
    [InlineData("Digest", false, "digest-none", "No digest yet.")]
    [InlineData("Digest", true, "digest-empty", "The last digest found no conversations in the last 7 days.")]
    [InlineData("Action items", false, "digest-none", "No digest yet.")]
    [InlineData("Action items", true, "digest-empty", "The last digest found no conversations in the last 7 days.")]
    public async Task DigestAndActionViewsExplainMissingOrEmptyDigests(string view, bool generated, string state, string message)
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(generated ? new(Now, []) : null));
        var tab = Render(context);

        // Act
        await Navigate(tab, view);

        // Assert
        Assert.Contains(message, tab.Find($"[data-state={state}]").TextContent);
        Assert.Empty(tab.FindAll(".digest-generated"));
    }

    [Fact]
    public async Task RecentConversationsOfferNoDigestRefresh()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(null));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Empty(tab.FindAll("button.refresh-digest"));
    }

    [Fact]
    public async Task TheDigestViewOffersADigestRefresh()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(null));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Digest");

        // Assert
        Assert.Equal("Refresh digest: conversations",
            tab.Find("[aria-labelledby=messages-digest-title] button.refresh-digest").GetAttribute("aria-label"));
    }

    [Fact]
    public async Task RefreshQueuesOneOwnerDigestJob()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(null), orchestrator);
        var tab = Render(context);
        await Navigate(tab, "Digest");

        // Act
        await tab.Find("button.refresh-digest").ClickAsync(new());

        // Assert
        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal((MailJobKinds.DigestMessages, null, "messages"), (request.Kind, request.ConnectionAlias, request.Source));
        Assert.Equal("Queued for Copilot…", tab.Find("[data-state=digest-queued]").TextContent);
        Assert.True(tab.Find("button.refresh-digest").HasAttribute("disabled"));
    }

    [Fact]
    public async Task ARunningRefreshShowsThatTheDigestIsBeingBuilt()
    {
        // Arrange
        var digest = new FakeDigest(null);
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeSource(OneThread), digest, orchestrator);
        var tab = Render(context);
        await Navigate(tab, "Digest");
        await tab.Find("button.refresh-digest").ClickAsync(new());

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([orchestrator.Queued! with { Status = WorkItemStatus.Running }], null, default, default)));

        // Assert
        Assert.Equal("Building your digest with Copilot…", tab.Find("[data-state=digest-running]").TextContent);
        Assert.Single(digest.RequestedOwners);
    }

    [Fact]
    public async Task ACompletedRefreshShowsTheNewDigest()
    {
        // Arrange
        var digest = new FakeDigest(null);
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeSource(OneThread), digest, orchestrator);
        var tab = Render(context);
        await Navigate(tab, "Digest");
        await tab.Find("button.refresh-digest").ClickAsync(new());
        digest.Result = SavedDigest;

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([orchestrator.Queued! with { Status = WorkItemStatus.Completed, UpdatedAt = Now.AddSeconds(5) }], null, default, default)));

        // Assert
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
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var job = Job("digest", MailJobKinds.DigestMessages, status) with { Message = "Copilot returned an invalid result.", ConnectionAlias = null };
        var tab = Render(context, [job]);

        // Act
        await Navigate(tab, "Digest");

        // Assert
        Assert.Equal(text, Text(tab.Find($"[data-state={state}]")));
        Assert.Equal(2, tab.FindAll(".digest-thread").Count);
        Assert.Equal(status is WorkItemStatus.Queued or WorkItemStatus.Running, tab.Find("button.refresh-digest").HasAttribute("disabled"));
    }

    [Fact]
    public async Task TheQueuedRefreshIsForgottenOnceTheJobsListHasSeenIt()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(null), orchestrator);
        var tab = Render(context);
        await Navigate(tab, "Digest");
        await tab.Find("button.refresh-digest").ClickAsync(new());
        var queued = orchestrator.Queued!;
        tab.Render(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([queued with { Status = WorkItemStatus.Completed, UpdatedAt = Now.AddSeconds(5) }], null, default, default)));

        // Act
        // The job later falls out of the recent jobs list.
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([], null, default, default)));

        // Assert
        Assert.Empty(tab.FindAll("[data-state=digest-queued]"));
        Assert.False(tab.Find("button.refresh-digest").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AFailedDigestReadKeepsTheLastDigest()
    {
        // Arrange
        var digest = new FakeDigest(SavedDigest);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await Navigate(tab, "Digest");
        digest.Failure = new TimeoutException();

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([CompletedDigestJob], null, default, default)));

        // Assert
        Assert.Equal(2, digest.RequestedOwners.Count);
        Assert.Equal(2, tab.FindAll(".digest-thread").Count);
        Assert.Empty(tab.FindAll("[data-state=digest-load-failed]"));
    }

    [Fact]
    public async Task AFailedDigestReadIsRetriedOnTheNextUpdateAndKeepsTheLastDigest()
    {
        // Arrange
        var digest = new FakeDigest(SavedDigest);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await Navigate(tab, "Digest");
        digest.Failure = new TimeoutException();
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([CompletedDigestJob], null, default, default)));
        digest.Failure = null;
        digest.Result = SavedDigest with { Topics = [SavedDigest.Topics[0]] };

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([CompletedDigestJob], null, default, default)));

        // Assert
        Assert.Equal(3, digest.RequestedOwners.Count);
        Assert.Single(tab.FindAll(".digest-thread"));
    }

    private static readonly WorkItemProgress CompletedDigestJob =
        Job("digest", MailJobKinds.DigestMessages, WorkItemStatus.Completed) with { ConnectionAlias = null };

    [Theory]
    [InlineData("Digest")]
    [InlineData("Action items")]
    public async Task AFirstDigestReadFailureIsAnnounced(string view)
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(null) { Failure = new TimeoutException() });
        var tab = Render(context);

        // Act
        await Navigate(tab, view);

        // Assert
        Assert.Equal("The saved digest couldn't be loaded. Try again in a moment.", Text(tab.Find("[data-state=digest-load-failed][role=status]")));
    }

    [Fact]
    public async Task ConversationsLeftOutOfTheDigestAreCounted()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest with { OmittedThreads = 12 }));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Digest");

        // Assert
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
    public async Task TheRailCountsActionItems()
    {
        // Arrange
        await using var context = CreateContext(CreateOlderThreadSource(), new FakeDigest(DigestWithActions));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("4", tab.RailItem("Action items").RailCount());
    }

    [Fact]
    public async Task ActionItemsAreOrderedByDueDateThenRecencyAndLabeledAsGenerated()
    {
        // Arrange
        var source = CreateOlderThreadSource();
        await using var context = CreateContext(source, new FakeDigest(DigestWithActions));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Action items");

        // Assert
        var section = tab.Find(".action-items");
        Assert.Equal("Action items", section.QuerySelector("h4")?.TextContent);
        var label = section.Closest(".copilot-output")!.QuerySelector(".generated-label")!.TextContent;
        Assert.Contains("Generated by Copilot", label);
        Assert.Contains("suggestions only", label);
        Assert.Contains("Nothing is sent", section.QuerySelector(".action-items-note")?.TextContent);
        Assert.Equal(["Approve the Q3 budget", "Send the slides", "Confirm dinner", "Book the room"],
            section.QuerySelectorAll(".action-text").Select(Text));
        Assert.Collection(section.QuerySelectorAll(".action-item"),
            item =>
            {
                Assert.Equal("Asked of you · Due Fri, Dec 18, 2026", Text(item.QuerySelector(".action-facts")!));
                Assert.Equal("2026-12-18", item.QuerySelector("time")?.GetAttribute("datetime"));
                Assert.Equal("Budget review", item.QuerySelector("button.action-thread")?.TextContent);
            },
            item => Assert.Equal("Asked of someone else · Due Mon, Dec 21, 2026", Text(item.QuerySelector(".action-facts")!)),
            item =>
            {
                Assert.Equal("Who it's asked of isn't stated · No due date stated", Text(item.QuerySelector(".action-facts")!));
                // A conversation that's no longer synced has nothing to open.
                Assert.Equal("(No subject)", item.QuerySelector("span.action-thread")?.TextContent);
            },
            item => Assert.Equal("Old thread", item.QuerySelector("button.action-thread")?.TextContent));
        // A digest thread outside the recent list is read so it can be opened.
        Assert.Equal(["mail.home.dinner", "mail.work.old"], Assert.Single(source.ReadKeys));
    }

    [Fact]
    public async Task OpeningAnOlderActionItemThreadSelectsItInOlderInDigest()
    {
        // Arrange
        await using var context = CreateContext(CreateOlderThreadSource(), new FakeDigest(DigestWithActions));
        var tab = Render(context);
        await Navigate(tab, "Action items");

        // Act
        await tab.FindAll("button.action-thread")[^1].ClickAsync(new());

        // Assert
        Assert.Equal("Older in digest", tab.SelectedRailItem().RailText());
        Assert.Equal("Old thread", Assert.Single(tab.FindAll(".older-threads .thread-row")).QuerySelector(".thread-row__subject")?.TextContent);
        Assert.Equal("Old thread", tab.DetailHeading().TextContent);
        Assert.Equal(["Book the room"], tab.DetailArticle().QuerySelectorAll(".action-text").Select(Text));
    }

    private static FakeSource CreateOlderThreadSource()
    {
        var source = new FakeSource(OneThread);
        source.Older.Add(new("mail.work.old", "work", new MessageSourceKind("Outlook"), "Old thread", 2, 2, Now.AddDays(-9), false));
        return source;
    }

    [Fact]
    public async Task DigestThreadsBeyondTheRecentListAreReadWithoutGrowingTheRecentList()
    {
        // Arrange
        var source = CreateBeyondRecentSource();
        await using var context = CreateContext(source, new FakeDigest(BeyondRecentDigest));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal([BeyondRecent.Key], Assert.Single(source.ReadKeys));
        Assert.Equal(50, tab.FindAll(".thread-row").Count);
    }

    [Fact]
    public async Task DigestThreadsBeyondTheRecentListAreListedSoTheyCanBeOpened()
    {
        // Arrange
        await using var context = CreateContext(CreateBeyondRecentSource(), new FakeDigest(BeyondRecentDigest));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Older in digest");

        // Assert
        var row = tab.Find(".older-threads .thread-row");
        Assert.Equal("3 participants · 4 messages · 2 hours ago", Text(row.QuerySelector(".thread-facts")!));
    }

    [Fact]
    public async Task TheDigestLinksThreadsBeyondTheRecentList()
    {
        // Arrange
        await using var context = CreateContext(CreateBeyondRecentSource(), new FakeDigest(BeyondRecentDigest));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Digest");

        // Assert
        Assert.Equal(["Recent 1", "Recent 51"], tab.FindAll("button.digest-thread__open").Select(Text));
    }

    [Fact]
    public async Task ActionItemsLinkThreadsBeyondTheRecentList()
    {
        // Arrange
        await using var context = CreateContext(CreateBeyondRecentSource(), new FakeDigest(BeyondRecentDigest));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Action items");

        // Assert
        Assert.Equal("Recent 51", tab.Find("button.action-thread").TextContent);
    }

    // The recent list shows at most 50 conversations; the digest covers up to 100.
    private static readonly PaneMessageThread[] FiftyRecent = [.. Enumerable.Range(1, 50).Select(i => new PaneMessageThread($"mail.work.r{i}", "work",
        new MessageSourceKind("Outlook"), $"Recent {i}", 1, 1, Now.AddMinutes(-i), false))];

    private static readonly PaneMessageThread BeyondRecent =
        new("mail.work.r51", "work", new MessageSourceKind("Outlook"), "Recent 51", 3, 4, Now.AddHours(-2), false);

    private static readonly PaneMessageDigest BeyondRecentDigest = new(Now, [new("Work", [
        new(FiftyRecent[0].Key, "Recent 1", "First.", false, FiftyRecent[0].LatestActivity),
        new(BeyondRecent.Key, "Recent 51", "Fifty-first.", false, BeyondRecent.LatestActivity)])])
    {
        ActionItems = [new("a51", BeyondRecent.Key, "Recent 51", "Reply to the fifty-first", PaneActionAssignee.Me, null, BeyondRecent.LatestActivity)]
    };

    private static FakeSource CreateBeyondRecentSource()
    {
        var source = new FakeSource(new(OneThread.Connections, FiftyRecent));
        source.Older.Add(BeyondRecent);
        return source;
    }

    [Fact]
    public async Task MarkingAnActionItemDoneSavesItForTheOwnerAndMovesItAfterTheOpenOnes()
    {
        // Arrange
        var digest = new FakeDigest(DigestWithActions);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await Navigate(tab, "Action items");

        // Act
        await tab.Find(".action-item button.action-done").ClickAsync(new());

        // Assert
        Assert.Equal((OwnerId, "a-soon", PaneActionItemState.Done), Assert.Single(digest.Marks));
        var done = tab.FindAll(".action-item")[^1];
        Assert.Equal(("done", "Approve the Q3 budget"), (done.GetAttribute("data-state"), done.QuerySelector(".action-text")?.TextContent));
        Assert.Null(done.QuerySelector("button.action-done"));
        // Marks never queue work.
        Assert.Single(digest.RequestedOwners);
    }

    [Fact]
    public async Task UndoingADoneActionItemReopensIt()
    {
        // Arrange
        var digest = new FakeDigest(DigestWithActions);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await Navigate(tab, "Action items");
        await tab.Find(".action-item button.action-done").ClickAsync(new());

        // Act
        await tab.Find(".action-item[data-state=done] button.action-undo").ClickAsync(new());

        // Assert
        Assert.Equal(("a-soon", PaneActionItemState.Open), (digest.Marks[^1].Key, digest.Marks[^1].State));
        Assert.Equal("Approve the Q3 budget", tab.Find(".action-item .action-text").TextContent);
    }

    [Fact]
    public async Task DismissingAnActionItemSavesItAndListsItWithTheDismissedItems()
    {
        // Arrange
        var digest = new FakeDigest(DigestWithActions);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await Navigate(tab, "Action items");

        // Act
        await tab.Find(".action-item button.action-dismiss").ClickAsync(new());

        // Assert
        Assert.Equal((OwnerId, "a-soon", PaneActionItemState.Dismissed), Assert.Single(digest.Marks));
        Assert.DoesNotContain("Approve the Q3 budget", tab.FindAll(".action-item-list > .action-item[data-state=open] .action-text").Select(Text));
        var dismissed = tab.Find(".dismissed-actions");
        Assert.Equal("1 dismissed item", dismissed.QuerySelector("summary")?.TextContent);
        Assert.Equal("Approve the Q3 budget", dismissed.QuerySelector(".action-text")?.TextContent);
        // A dismissed item still names its thread.
        Assert.Equal("Budget review", dismissed.QuerySelector(".action-thread")?.TextContent);
    }

    [Fact]
    public async Task RestoringADismissedActionItemReopensIt()
    {
        // Arrange
        var digest = new FakeDigest(DigestWithActions);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await Navigate(tab, "Action items");
        await tab.Find(".action-item button.action-dismiss").ClickAsync(new());

        // Act
        await tab.Find(".dismissed-actions button.action-restore").ClickAsync(new());

        // Assert
        Assert.Equal(("a-soon", PaneActionItemState.Open), (digest.Marks[^1].Key, digest.Marks[^1].State));
        Assert.Empty(tab.FindAll(".dismissed-actions"));
        Assert.Equal(2, digest.Marks.Count);
        // Marks never queue work.
        Assert.Single(digest.RequestedOwners);
    }

    [Fact]
    public async Task AThreadsDetailListsItsActionItemsWithoutLinkingBackToIt()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(DigestWithActions));
        var tab = Render(context);

        // Act
        await tab.Find(".thread-row").ClickAsync(new());

        // Assert
        var detail = tab.DetailArticle();
        Assert.Equal(["Approve the Q3 budget", "Send the slides"], detail.QuerySelectorAll(".action-text").Select(Text));
        Assert.Empty(detail.QuerySelectorAll(".action-thread"));
    }

    [Fact]
    public async Task MarkingAnActionItemDoneFromItsThreadDetailSavesItAndUpdatesTheRailCount()
    {
        // Arrange
        var digest = new FakeDigest(DigestWithActions);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await tab.Find(".thread-row").ClickAsync(new());

        // Act
        await tab.DetailArticle().QuerySelector("button.action-done")!.ClickAsync(new());

        // Assert
        Assert.Equal((OwnerId, "a-soon", PaneActionItemState.Done), Assert.Single(digest.Marks));
        Assert.Equal(["open", "done"], tab.DetailArticle().QuerySelectorAll(".action-item").Select(item => item.GetAttribute("data-state")!));
        Assert.Equal("3", tab.RailItem("Action items").RailCount());
    }

    [Theory]
    [InlineData(false, "action-done", "That change couldn't be saved. Try again in a moment.")]
    [InlineData(true, "action-dismiss", "That action item is no longer in your digest.")]
    public async Task AFailedOrStaleMarkIsAnnouncedFromThreadDetail(bool stale, string action, string message)
    {
        // Arrange
        var digest = new FakeDigest(DigestWithActions);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await tab.Find(".thread-row").ClickAsync(new());
        if (stale)
        {
            digest.MarkResult = false;
            digest.Result = SavedDigest;
        }
        else
        {
            digest.MarkFailure = new TimeoutException();
        }

        // Act
        await tab.DetailArticle().QuerySelector($"button.{action}")!.ClickAsync(new());

        // Assert
        Assert.True(tab.Shell().DetailRequest > 0);
        Assert.Equal(PaneRegion.CommandInfo, tab.RegionOf("action-notice"));
        Assert.Equal(message, Text(tab.Find("[data-state=action-notice][role=status]")));
        var items = tab.DetailArticle().QuerySelectorAll(".action-item");
        if (stale)
        {
            Assert.Empty(items);
        }
        else
        {
            Assert.Equal("open", items[0].GetAttribute("data-state"));
        }
    }

    [Fact]
    public async Task SavedMarksAreShown()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(DigestWithSavedMarks));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Action items");

        // Assert
        Assert.Equal(["open", "open", "done"], tab.FindAll(".action-item-list > .action-item").Take(3).Select(item => item.GetAttribute("data-state")!));
        Assert.Equal("1 dismissed item", tab.Find(".dismissed-actions summary").TextContent);
    }

    [Fact]
    public async Task AFailedMarkIsReportedAndLeavesTheItemOpen()
    {
        // Arrange
        var digest = new FakeDigest(DigestWithSavedMarks) { MarkFailure = new TimeoutException() };
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await Navigate(tab, "Action items");

        // Act
        await tab.Find(".action-item button.action-done").ClickAsync(new());

        // Assert
        Assert.Equal("That change couldn't be saved. Try again in a moment.", Text(Assert.Single(tab.FindAll("[data-state=action-notice][role=status]"))));
        Assert.Equal("open", tab.Find(".action-item").GetAttribute("data-state"));
    }

    [Fact]
    public async Task AStaleMarkIsReportedAndRereadsTheDigest()
    {
        // Arrange
        var digest = new FakeDigest(DigestWithSavedMarks) { MarkResult = false };
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = Render(context);
        await Navigate(tab, "Action items");

        // Act
        await tab.Find(".action-item button.action-done").ClickAsync(new());

        // Assert
        Assert.Equal("That action item is no longer in your digest.", Text(Assert.Single(tab.FindAll("[data-state=action-notice][role=status]"))));
        Assert.Equal(2, digest.RequestedOwners.Count);
    }

    private static readonly PaneMessageDigest DigestWithSavedMarks = DigestWithActions with
    {
        ActionItems = [.. DigestWithActions.ActionItems.Select(item => item.Key switch
        {
            "a-soon" => item with { State = PaneActionItemState.Done },
            "a-older" => item with { State = PaneActionItemState.Dismissed },
            _ => item
        })]
    };

    [Fact]
    public async Task ADigestWithOnlyDismissedItemsSaysNoneAreOpen()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest with
        {
            ActionItems = [new("a", "mail.work.budget", "Budget review", "Approve", PaneActionAssignee.Me, null, Now, PaneActionItemState.Dismissed)]
        }));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Action items");

        // Assert
        Assert.Equal("No open action items.", tab.Find("[data-state=action-items-empty]").TextContent);
        Assert.Empty(tab.FindAll(".action-items > .action-item-list"));
    }

    [Fact]
    public async Task ADigestWithoutActionItemsSaysSo()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var tab = Render(context);

        // Act
        await Navigate(tab, "Action items");

        // Assert
        Assert.Empty(tab.FindAll(".action-items"));
        Assert.Equal("This digest has no action items.", Text(tab.Find("[data-state=action-items-none]")));
    }

    [Theory]
    [InlineData("mail.work.budget")]
    [InlineData("mail.Älvsjö mail.x/y+z=")]
    public void ThreadRoutesCarryAnOpaqueUrlSafeKey(string key)
    {
        // Arrange
        var routes = new PaneRoutes([new MessagesPaneView()]);

        // Act
        var href = routes.Href(MessagesPaneView.Thread(key))!;

        // Assert
        Assert.StartsWith("./messages/threads/", href);
        Assert.DoesNotContain(key, href);
    }

    [Theory]
    [InlineData("mail.work.budget")]
    [InlineData("mail.Älvsjö mail.x/y+z=")]
    public void ThreadRoutesCarryAnOpaqueUrlSafeKeyAndRoundTrip(string key)
    {
        // Arrange
        var routes = new PaneRoutes([new MessagesPaneView()]);
        var href = routes.Href(MessagesPaneView.Thread(key))!;

        // Act
        var destination = routes.Match(href[2..]);

        // Assert
        Assert.Equal(MessagesPaneView.Thread(key), destination);
    }

    [Fact]
    public void ThePaneRouteHasNoThreadSegment()
    {
        // Arrange
        var routes = new PaneRoutes([new MessagesPaneView()]);

        // Act
        var href = routes.Href(new PaneDestination(MessagesPaneView.PaneId));

        // Assert
        Assert.Equal("./messages", href);
    }

    [Theory]
    [InlineData("messages/threads")]
    [InlineData("messages/threads/not+base64")]
    [InlineData("messages/threads/bWFpbC53b3JrLmJ1ZGdldA=")]
    [InlineData("messages/threads/bWFpbC53b3JrLmJ1ZGdldB")]
    [InlineData("messages/threads/_w")]
    [InlineData("messages/threads/bWFpbC53b3JrLmJ1ZGdldA/extra")]
    [InlineData("messages/conversations/bWFpbC53b3JrLmJ1ZGdldA")]
    public void MalformedThreadPathsAreNotRoutes(string path)
    {
        // Arrange
        var routes = new PaneRoutes([new MessagesPaneView()]);

        // Act
        var destination = routes.Match(path);

        // Assert
        Assert.Null(destination);
    }

    [Fact]
    public async Task ALinkedConversationShowsItIsLoadingUntilItsReadCompletes()
    {
        // Arrange
        var links = new DirectLinkFixture();
        await using var context = CreateContext(links.Source);
        var host = new LinkHost(context);

        // Act
        var tab = host.Render(MessagesPaneView.Thread(DirectLinkFixture.SlowKey));

        // Assert
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("conversation-detail"));
        Assert.Equal("Loading conversation…", tab.DetailArticle().QuerySelector("[data-state=loading]")?.TextContent);
    }

    [Fact]
    public async Task LinkingAnotherConversationCancelsThePendingReadAndOpensOneOutsideTheLists()
    {
        // Arrange
        var links = new DirectLinkFixture();
        await using var context = CreateContext(links.Source);
        var host = new LinkHost(context);
        var tab = host.Render(MessagesPaneView.Thread(DirectLinkFixture.SlowKey));

        // Act
        host.Show(MessagesPaneView.Thread(DirectLinkFixture.UnlistedKey));

        // Assert
        Assert.True(links.FirstRead.IsCancellationRequested);
        var detail = tab.DetailArticle();
        Assert.Equal("Archived plan", tab.DetailHeading().TextContent);
        Assert.Equal("Old plan", detail.QuerySelector(".thread-message__body")?.TextContent);
        Assert.Equal("Outlook · Work mail", detail.QuerySelector(".thread-source")?.TextContent);
        Assert.Empty(tab.FindAll(".thread-row[aria-current=true]"));
    }

    [Fact]
    public async Task ALinkedConversationThatIsntTheOwnersLooksUnavailableAndOffersNoActions()
    {
        // Arrange
        var links = new DirectLinkFixture();
        await using var context = CreateContext(links.Source);
        var host = new LinkHost(context);
        var tab = host.Render(MessagesPaneView.Thread(DirectLinkFixture.UnlistedKey));

        // Act
        host.Show(MessagesPaneView.Thread("mail.other-owner.key"));

        // Assert
        var detail = tab.DetailArticle();
        Assert.Contains("This conversation is unavailable.", detail.QuerySelector("[data-state=notice]")?.TextContent);
        Assert.DoesNotContain("Archived plan", detail.TextContent);
        Assert.Empty(detail.QuerySelectorAll("button"));
        Assert.Single(tab.FindAll(".thread-row"));
    }

    [Fact]
    public async Task ChoosingAListedConversationFromAnUnavailableLinkNavigatesToIt()
    {
        // Arrange
        var links = new DirectLinkFixture();
        await using var context = CreateContext(links.Source);
        var host = new LinkHost(context);
        var tab = host.Render(MessagesPaneView.Thread("mail.other-owner.key"));

        // Act
        await tab.Find(".thread-row").ClickAsync(new());

        // Assert
        Assert.Equal(MessagesPaneView.Thread("mail.work.budget"), Assert.Single(host.Navigated));
        Assert.Equal(["mail.other-owner.key"], links.Source.MessageReads);
    }

    [Fact]
    public async Task ClearingTheLinkShowsThatNoConversationIsSelected()
    {
        // Arrange
        var links = new DirectLinkFixture();
        await using var context = CreateContext(links.Source);
        var host = new LinkHost(context);
        var tab = host.Render(MessagesPaneView.Thread(DirectLinkFixture.UnlistedKey));

        // Act
        host.Show(new PaneDestination(MessagesPaneView.PaneId));

        // Assert
        Assert.NotNull(tab.DetailArticle().QuerySelector("[data-state=no-selection]"));
    }

    [Fact]
    public async Task OpeningADigestLinkNavigatesToTheConversationInRecent()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var host = new LinkHost(context) { Follow = true };
        var tab = host.Render(new PaneDestination(MessagesPaneView.PaneId));
        await Navigate(tab, "Digest");

        // Act
        await tab.Find("button.digest-thread__open").ClickAsync(new());

        // Assert
        Assert.Equal(MessagesPaneView.Thread("mail.work.budget"), host.Current);
        Assert.Equal("Recent", tab.SelectedRailItem().RailText());
        Assert.Equal("Budget review", tab.DetailHeading().TextContent);
    }

    [Fact]
    public async Task HistoryBackFromADigestLinkReturnsToTheDigest()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var host = new LinkHost(context) { Follow = true };
        var tab = host.Render(new PaneDestination(MessagesPaneView.PaneId));
        await Navigate(tab, "Digest");
        await tab.Find("button.digest-thread__open").ClickAsync(new());

        // Act
        host.Show(new PaneDestination(MessagesPaneView.PaneId));

        // Assert
        Assert.Equal("Digest", tab.SelectedRailItem().RailText());
        Assert.NotNull(tab.Find("button.digest-thread__open"));
    }

    [Fact]
    public async Task HistoryForwardAfterReturningToTheDigestReopensTheConversation()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var host = new LinkHost(context) { Follow = true };
        var tab = host.Render(new PaneDestination(MessagesPaneView.PaneId));
        await Navigate(tab, "Digest");
        await tab.Find("button.digest-thread__open").ClickAsync(new());
        host.Show(new PaneDestination(MessagesPaneView.PaneId));

        // Act
        host.Show(MessagesPaneView.Thread("mail.work.budget"));

        // Assert
        Assert.Equal("Recent", tab.SelectedRailItem().RailText());
        Assert.Equal("true", tab.Find(".thread-row").GetAttribute("aria-current"));
        Assert.Equal("Dana needs budget approval by Friday.", tab.DetailArticle().QuerySelector(".digest-summary")?.TextContent);
    }

    [Fact]
    public async Task ALinkedConversationShowsWhenTheListFails()
    {
        // Arrange
        var source = new FakeSource(OneThread, new TimeoutException());
        await using var context = CreateContext(source);
        var host = new LinkHost(context) { CanNavigate = false };

        // Act
        var tab = host.Render(MessagesPaneView.Thread("mail.work.budget"));

        // Assert
        Assert.NotNull(tab.Find("[data-state=load-failed]"));
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("conversation-detail"));
        Assert.Equal("Budget review", tab.DetailHeading().TextContent);
    }

    [Fact]
    public async Task AnUnavailableLinkedConversationShowsWhenNoAccountIsConnected()
    {
        // Arrange
        var source = new FakeSource(OneThread, new TimeoutException());
        await using var context = CreateContext(source);
        var host = new LinkHost(context) { CanNavigate = false };
        var tab = host.Render(MessagesPaneView.Thread("mail.work.budget"));
        source.Failure = null;
        source.Result = PaneMessages.Empty;
        await tab.Find("[data-state=load-failed] button").ClickAsync(new());

        // Act
        host.Show(MessagesPaneView.Thread("mail.work.gone"));

        // Assert
        Assert.NotNull(tab.Find("[data-state=no-account]"));
        Assert.Contains("This conversation is unavailable.", tab.DetailArticle().QuerySelector("[data-state=notice]")?.TextContent);
    }

    [Fact]
    public async Task AFailedReadOfTheLinkedConversationIsReported()
    {
        // Arrange
        var source = new FakeSource(OneThread) { PendingThread = (_, _) => Task.FromException<PaneThreadDetail?>(new TimeoutException()) };
        await using var context = CreateContext(source, new FakeDigest(SavedDigest));
        var host = new LinkHost(context);

        // Act
        var tab = host.Render(MessagesPaneView.Thread("mail.work.budget"));

        // Assert
        Assert.Contains("couldn't be loaded", tab.DetailArticle().QuerySelector("[data-state=messages-failed]")?.TextContent);
    }

    [Fact]
    public async Task ChoosingTheConversationTheLinkAlreadyNamesReadsItAgainRatherThanNavigating()
    {
        // Arrange
        var source = new FakeSource(OneThread) { PendingThread = (_, _) => Task.FromException<PaneThreadDetail?>(new TimeoutException()) };
        await using var context = CreateContext(source, new FakeDigest(SavedDigest));
        var host = new LinkHost(context);
        var tab = host.Render(MessagesPaneView.Thread("mail.work.budget"));
        source.PendingThread = null;

        // Act
        await tab.Find(".thread-row").ClickAsync(new());

        // Assert
        Assert.Empty(host.Navigated);
        Assert.Equal(2, source.MessageReads.Count);
        Assert.Empty(tab.FindAll("[data-state=messages-failed]"));
    }

    [Fact]
    public async Task EnteringADigestViewLeavesTheConversationPath()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var host = new LinkHost(context);
        var tab = host.Render(MessagesPaneView.Thread("mail.work.budget"));

        // Act
        await Navigate(tab, "Digest");

        // Assert
        Assert.Equal(new PaneDestination(MessagesPaneView.PaneId), Assert.Single(host.Navigated));
    }

    [Fact]
    public async Task ArrivingAtThePaneAfterLeavingTheConversationPathKeepsTheDigestSelected()
    {
        // Arrange
        await using var context = CreateContext(new FakeSource(OneThread), new FakeDigest(SavedDigest));
        var host = new LinkHost(context);
        var tab = host.Render(MessagesPaneView.Thread("mail.work.budget"));
        await Navigate(tab, "Digest");

        // Act
        host.Show(host.Navigated[0]);

        // Assert
        Assert.Equal("Digest", tab.SelectedRailItem().RailText());
    }

    private static Task Navigate<TComponent>(IRenderedComponent<TComponent> tab, string text) where TComponent : IComponent =>
        tab.RailItem(text).ClickAsync(new());

    // Renders the pane under a navigation that records requests and, when following, moves to them.
    private sealed class LinkHost(BunitContext context)
    {
        private IRenderedComponent<CascadingValue<PaneNavigation>>? _tab;

        public PaneDestination Current { get; private set; } = new(MessagesPaneView.PaneId);
        public List<PaneDestination> Navigated { get; } = [];
        public bool Follow { get; init; }
        public bool CanNavigate { get; init; } = true;

        public IRenderedComponent<CascadingValue<PaneNavigation>> Render(PaneDestination destination)
        {
            Current = destination;
            return _tab = context.Render<CascadingValue<PaneNavigation>>(Parameters);
        }

        public void Show(PaneDestination destination)
        {
            Current = destination;
            _tab!.Render(Parameters);
        }

        private void Navigate(PaneDestination destination)
        {
            Navigated.Add(destination);
            if (Follow)
                Show(destination);
        }

        private void Parameters(ComponentParameterCollectionBuilder<CascadingValue<PaneNavigation>> parameters) =>
            parameters.Add(c => c.Value, new PaneNavigation(Current,
                    CanNavigate ? EventCallback.Factory.Create<PaneDestination>(this, Navigate) : default))
                .AddChildContent<MessagesTab>(child => child.Add(t => t.Context, new PaneViewContext([], null, default, default)));
    }

    // A slow read that a later link cancels, an archived conversation outside the lists, and nothing else.
    private sealed class DirectLinkFixture
    {
        public const string SlowKey = "mail.work.slow";
        public const string UnlistedKey = "mail.work.archived";

        private readonly TaskCompletionSource<PaneThreadDetail?> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DirectLinkFixture()
        {
            var unlisted = new PaneMessageThread(UnlistedKey, "work", new MessageSourceKind("Outlook"), "Archived plan", 2, 2,
                Now.AddDays(-20), false);
            Source.Messages[UnlistedKey] = [new("Dana", Now.AddDays(-20), false, "Preview", PaneMessageBodyState.Saved, "Old plan")];
            Source.PendingThread = (key, ct) =>
            {
                if (key == SlowKey)
                {
                    FirstRead = ct;
                    return _pending.Task;
                }
                return Task.FromResult(key == UnlistedKey ? new PaneThreadDetail(unlisted, OneThread.Connections[0], Source.Messages[key]) : null);
            };
        }

        public FakeSource Source { get; } = new(OneThread);
        public CancellationToken FirstRead { get; private set; }
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<MessagesTab> tab, string text) =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private static WorkItemProgress Job(string id, JobKind kind, WorkItemStatus status) =>
        new(id, "Mail", id, status, 0, "", Now, [], [], kind, "work");

    [Fact]
    public async Task InboxChangesReloadConversationsButNotTheDigest()
    {
        // Arrange
        var source = new FakeSource(OneThread);
        var digest = new FakeDigest(null) { Failure = new TimeoutException() };
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(source, digest);
        var tab = RenderWithChanges(context, changes);
        var (lists, digests) = (source.RequestedOwners.Count, digest.RequestedOwners.Count);

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, MailChangeTopics.Inbox("work")));

        // Assert
        Assert.Equal((lists + 1, digests), (source.RequestedOwners.Count, digest.RequestedOwners.Count));
    }

    [Fact]
    public async Task InboxChangesReloadConversationsAndJobChangesRetryAFailedDigest()
    {
        // Arrange
        var source = new FakeSource(OneThread);
        var digest = new FakeDigest(null) { Failure = new TimeoutException() };
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(source, digest);
        var tab = RenderWithChanges(context, changes);
        var (lists, digests) = (source.RequestedOwners.Count, digest.RequestedOwners.Count);
        digest.Failure = null;

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Jobs));

        // Assert
        Assert.Equal((lists, digests + 1), (source.RequestedOwners.Count, digest.RequestedOwners.Count));
    }

    [Fact]
    public async Task OnceTheDigestLoadedJobChangesAloneDontRereadIt()
    {
        // Arrange
        var source = new FakeSource(OneThread);
        var digest = new FakeDigest(null) { Failure = new TimeoutException() };
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(source, digest);
        var tab = RenderWithChanges(context, changes);
        digest.Failure = null;
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Jobs));
        var digests = digest.RequestedOwners.Count;

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Jobs));

        // Assert
        Assert.Equal(digests, digest.RequestedOwners.Count);
    }

    [Fact]
    public async Task AccountChangesDiscardPreviouslyVisibleDigestWhileItReloads()
    {
        // Arrange
        var source = new FakeSource(OneThread);
        var digest = new FakeDigest(DigestWithActions);
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(source, digest);
        var tab = RenderWithChanges(context, changes);
        await Navigate(tab, "Action items");
        tab.WaitForElement(".action-item");
        digest.PendingRead = new TaskCompletionSource<PaneMessageDigest?>(TaskCreationOptions.RunContinuationsAsynchronously).Task;

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Account("work")));

        // Assert
        Assert.Empty(tab.FindAll(".action-item"));
        Assert.Equal(2, source.RequestedOwners.Count);
        Assert.Equal(2, digest.RequestedOwners.Count);
    }

    [Fact]
    public async Task AccountChangesDiscardPreviouslyVisibleDigestEvenIfTheReloadFails()
    {
        // Arrange
        var digest = new FakeDigest(DigestWithActions);
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(new FakeSource(OneThread), digest);
        var tab = RenderWithChanges(context, changes);
        await Navigate(tab, "Action items");
        tab.WaitForElement(".action-item");
        var pending = new TaskCompletionSource<PaneMessageDigest?>(TaskCreationOptions.RunContinuationsAsynchronously);
        digest.PendingRead = pending.Task;
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Account("work")));

        // Act
        pending.SetException(new TimeoutException());

        // Assert
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll("[data-state=digest-load-failed]")));
        Assert.Empty(tab.FindAll(".action-item"));
    }

    private static IRenderedComponent<MessagesTab> RenderWithChanges(BunitContext context, FakeOwnerChanges changes)
    {
        context.Services.AddSingleton<IOwnerChanges>(changes);
        context.AddCurrentUser();
        return context.Render<MessagesTab>(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([], null, default, default, OwnerId: OwnerId)));
    }

    private static BunitContext CreateContext(FakeSource source, FakeDigest? digest = null, FakeOrchestrator? orchestrator = null)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<IMessagesPaneSource>(source);
        context.Services.AddSingleton<IMessagesPaneDigest>(digest ?? new FakeDigest(null));
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator ?? new FakeOrchestrator());
        context.Services.AddSingleton<IPaneFailures, FakeFailures>();
        context.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        context.Services.AddLogging();
        context.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        context.AddCurrentUser(OwnerId);
        return context;
    }

    private static IRenderedComponent<MessagesTab> Render(BunitContext context, IReadOnlyList<WorkItemProgress>? jobs = null) =>
        context.Render<MessagesTab>(parameters => parameters.Add(t => t.Title, "Messages")
            .Add(t => t.Context, new PaneViewContext(jobs ?? [], null, default, default)));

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

        public Task<PaneMessages> ListRecentAsync(CancellationToken ct)
        {
            RequestedOwners.Add(OwnerId);
            return Failure is not null ? Task.FromException<PaneMessages>(Failure) : Task.FromResult(Result);
        }

        public Task<IReadOnlyList<PaneMessageThread>> ReadThreadsAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
        {
            ReadKeys.Add([.. keys.Order(StringComparer.Ordinal)]);
            return Task.FromResult<IReadOnlyList<PaneMessageThread>>([.. Older.Where(thread => keys.Contains(thread.Key))]);
        }

        public Dictionary<string, IReadOnlyList<PaneThreadMessage>> Messages { get; } = new(StringComparer.Ordinal);
        public List<string> MessageReads { get; } = [];

        public Func<string, CancellationToken, Task<PaneThreadDetail?>>? PendingThread { get; set; }

        public Task<PaneThreadDetail?> ReadThreadAsync(string key, CancellationToken ct)
        {
            MessageReads.Add(key);
            if (PendingThread is { } pending)
            {
                return pending(key, ct);
            }
            var thread = Result.Threads.Concat(Older).FirstOrDefault(thread => thread.Key == key);
            return Task.FromResult(thread is null ? null : new PaneThreadDetail(thread,
                Result.Connections.First(connection => connection.Alias == thread.ConnectionAlias), Messages.GetValueOrDefault(key) ?? []));
        }
    }

    private sealed class FakeDigest(PaneMessageDigest? result) : IMessagesPaneDigest
    {
        public PaneMessageDigest? Result { get; set; } = result;
        public Exception? Failure { get; set; }
        public Task<PaneMessageDigest?>? PendingRead { get; set; }
        public List<Guid> RequestedOwners { get; } = [];

        public List<(Guid Owner, string Key, PaneActionItemState State)> Marks { get; } = [];
        public bool MarkResult { get; set; } = true;
        public Exception? MarkFailure { get; set; }

        public Task<PaneMessageDigest?> ReadAsync(CancellationToken ct)
        {
            RequestedOwners.Add(OwnerId);
            return PendingRead ?? (Failure is not null ? Task.FromException<PaneMessageDigest?>(Failure) : Task.FromResult(Result));
        }

        public Task<bool> SetActionItemStateAsync(string itemKey, PaneActionItemState state, CancellationToken ct)
        {
            if (MarkFailure is not null)
            {
                return Task.FromException<bool>(MarkFailure);
            }

            Marks.Add((OwnerId, itemKey, state));
            return Task.FromResult(MarkResult);
        }
    }

    private sealed class FakeOrchestrator : IAgentOrchestratorService
    {
        public List<(Guid Owner, TabWorkRequest Request)> Requests { get; } = [];
        public WorkItemProgress? Queued { get; private set; }

        public Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add((OwnerId, request));
            Queued = new WorkItemProgress("digest-job", request.Source, request.Title, WorkItemStatus.Queued, 0, "", Now, [], [],
                request.Kind);
            return Task.FromResult(Queued);
        }

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsSavedDataUnavailable(Exception exception) => false;
    }
}
