using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Mail;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Mail;

[Trait("Category", "Unit")]
public sealed class MailTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly PaneInboxMailbox Gmail = new("gmail-1", "Alice Gmail", "Gmail", Now.AddMinutes(-5), null, false, false);
    private static readonly PaneInboxMailbox CleanupGmail = Gmail with { CanMoveMail = true };

    [Fact]
    public async Task CalendarOnlyAccountOffersReadMailAccessInsteadOfMailboxActions()
    {
        // Arrange
        var overview = Overview() with { Mailboxes = [Gmail with { CanReadMail = false }] };
        await using var context = CreateContext(new FakeInbox(overview));

        // Act
        var tab = Render(context);

        // Assert
        var mailbox = tab.Find(".inbox-mailbox");
        Assert.Contains("can't read mail", mailbox.TextContent);
        Assert.Equal("./connections/accounts/gmail-1?accounts=change&account=gmail-1&addAccess=mail.read", mailbox.QuerySelector("a")?.GetAttribute("href"));
        Assert.Empty(mailbox.QuerySelectorAll("button"));
    }

    [Fact]
    public async Task DigestShowsCountsForTheDefaultMailbox()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(new FakeBriefing(OwnerId));

        // Act
        var digest = RenderDigest(context, []);

        // Assert
        Assert.Equal(["1", "1"], digest.FindAll(".digest-counts strong").Select(count => count.TextContent));
    }

    [Fact]
    public async Task SelectingAnotherMailboxInTheDigestShowsItsBriefing()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(new FakeBriefing(OwnerId));
        var digest = RenderDigest(context, []);

        // Act
        await digest.Find("select").ChangeAsync(new ChangeEventArgs { Value = "gmail-1" });

        // Assert
        Assert.Empty(digest.FindAll(".digest-counts"));
        Assert.Contains("No saved briefing yet.", digest.Markup);
    }

    [Fact]
    public async Task DigestReviewOpensTheSelectedMailboxBriefingWithoutQueueingWork()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(new FakeBriefing(OwnerId));
        List<PaneDestination> selected = [];
        var digest = RenderDigest(context, selected);
        await digest.Find("select").ChangeAsync(new ChangeEventArgs { Value = "gmail-1" });

        // Act
        await digest.Find(".digest-actions button").ClickAsync(new());

        // Assert
        Assert.Equal(PaneDestination.MailBriefing("gmail-1"), Assert.Single(selected));
        Assert.Empty(orchestrator.Requests);
    }

    [Fact]
    public async Task DigestRefreshQueuesABriefingForTheSelectedMailbox()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(new FakeBriefing(OwnerId));
        var digest = RenderDigest(context, []);
        await digest.Find("select").ChangeAsync(new ChangeEventArgs { Value = "gmail-1" });

        // Act
        await digest.Find("button[aria-label='Refresh briefing']").ClickAsync(new());

        // Assert
        var request = Assert.Single(orchestrator.Requests);
        Assert.Equal((OwnerId, "gmail-1", MailJobKinds.DigestInboxBriefing), (request.OwnerId, request.Request.ConnectionAlias, request.Request.Kind));
    }

    [Fact]
    public async Task TodayDisclosesWhatTriageSendsAndStores()
    {
        // Arrange
        var inputs = new FakeBriefing { Triage = new(Guid.NewGuid(), false, false, false, null, null) { RequiresRenewal = true } };
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);

        // Act
        var digest = context.Render<InboxDigestCard>(p => p.Add(c => c.Context, PaneContext()));

        // Assert
        Assert.Contains("Review updated triage disclosure", digest.Find("details summary").TextContent);
        Assert.Contains("Automatic triage is paused", digest.Find("details").TextContent);
        var sent = digest.FindAll("details p").Single(p => p.TextContent.Contains("configured Copilot service")).TextContent;
        Assert.Contains("folder names", sent);
        Assert.Contains("readable text from entire accessible conversations", sent);
        Assert.Contains("sent or archived messages in the same thread, with sender, subject and time", sent);
        Assert.Contains("does not send attachments, load images or follow links", sent);
        var stored = digest.FindAll("details p").Single(p => p.TextContent.Contains("mail sync stores")).TextContent;
        Assert.Contains("protected full plain-text email bodies for Inbox, Sent and watched folders", stored);
        Assert.Contains("does not record triage sessions or prompts in its Copilot session journal", stored);
        Assert.DoesNotContain("mail sync stores", sent);
    }

    [Fact]
    public async Task EnablingAutomaticTriageWaitsForTheFirstFullSync()
    {
        // Arrange
        var inputs = new FakeBriefing { Triage = new(Guid.NewGuid(), false, false, false, null, null) { RequiresRenewal = true } };
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var digest = context.Render<InboxDigestCard>(p => p.Add(c => c.Context, PaneContext()));

        // Act
        await digest.FindAll("button").Single(b => b.TextContent == "Enable automatic triage").ClickAsync(new());

        // Assert
        Assert.Contains("waiting for the first full Inbox sync", digest.Markup);
        Assert.DoesNotContain("Automatic triage is paused", digest.Markup);
        Assert.Empty(digest.FindAll(".digest-title button"));
        Assert.Empty(orchestrator.Requests);
    }

    [Fact]
    public async Task TodayDisclosesFullTextAndShowsBackgroundResultsWithoutClickingRefresh()
    {
        // Arrange
        var inputs = new FakeBriefing { Triage = new(Guid.NewGuid(), false, false, false, null, null) { RequiresRenewal = true } };
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var digest = await RenderDigestWithAutomaticTriageAsync(context, inputs);

        // Act
        digest.Render(p => p.Add(c => c.Context, PaneContext(
            new WorkItemProgress(inputs.Briefing.JobId.ToString(), "mail", "Automatic Inbox triage", WorkItemStatus.Completed,
                100, "Ready", Now, [], [], MailJobKinds.TriageInbox, "outlook-1"))));

        // Assert
        Assert.Contains("Last complete briefing", digest.Markup);
        Assert.Equal("21", digest.Find(".digest-counts strong").TextContent);
        Assert.Empty(inputs.PageReads);
        Assert.DoesNotContain("Sign budget.", digest.Markup);
    }

    [Fact]
    public async Task ReadingTheBackgroundBriefingLoadsItsFirstPage()
    {
        // Arrange
        var inputs = new FakeBriefing { Triage = new(Guid.NewGuid(), false, false, false, null, null) { RequiresRenewal = true } };
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var digest = await RenderDigestWithAutomaticTriageAsync(context, inputs);
        ShowCompletedTriage(digest, inputs);

        // Act
        await digest.FindAll("button").Single(b => b.TextContent.Trim() == "Read briefing").ClickAsync(new());

        // Assert
        Assert.Contains("Sign budget.", digest.Markup);
        Assert.Contains("Review budget", digest.Markup);
        Assert.Contains("No action suggested.", digest.Markup);
        Assert.Equal((0, 20), Assert.Single(inputs.PageReads));
        Assert.DoesNotContain("Extra message 17", digest.Markup);
    }

    [Fact]
    public async Task NextBriefingPageLoadsTheFollowingMessagesWithoutQueueingWork()
    {
        // Arrange
        var inputs = new FakeBriefing { Triage = new(Guid.NewGuid(), false, false, false, null, null) { RequiresRenewal = true } };
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var digest = await RenderDigestWithAutomaticTriageAsync(context, inputs);
        ShowCompletedTriage(digest, inputs);
        await digest.FindAll("button").Single(b => b.TextContent.Trim() == "Read briefing").ClickAsync(new());

        // Act
        await digest.FindAll("button").Single(b => b.TextContent == "Next page").ClickAsync(new());

        // Assert
        Assert.Equal((20, 20), inputs.PageReads[^1]);
        Assert.Contains("Extra message 17", digest.Markup);
        Assert.DoesNotContain("Sign budget.", digest.Markup);
        Assert.Empty(orchestrator.Requests);
    }

    [Fact]
    public async Task BriefingRailShowsTheMailboxBriefing()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(new FakeBriefing(OwnerId));
        var tab = Render(context);

        // Act
        ShowView(tab, "Briefing");

        // Assert
        Assert.Equal("page", RailItem(tab, "Briefing").GetAttribute("aria-current"));
        Assert.Contains("Why it needs you: You were asked to sign.", tab.Find(".inbox-briefing").TextContent);
        Assert.Contains(tab.FindAll(".inbox-briefing summary"), summary => summary.TextContent.Contains("Projects"));
        Assert.Contains("Junk to approve", tab.Find(".inbox-briefing").TextContent);
    }

    [Fact]
    public async Task OpeningABriefingMessageShowsItsOriginalForThatMailbox()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var tab = Render(context);
        ShowView(tab, "Briefing");

        // Act
        await tab.Find(".inbox-briefing details button").ClickAsync(new());

        // Assert
        Assert.Contains("Synthetic &lt;preview&gt;", tab.Markup);
        Assert.Equal((OwnerId, "outlook-1", "needs"), Assert.Single(inputs.Originals));
    }

    [Fact]
    public async Task ApplyAllPreparesACleanupReviewForTheMailbox()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        var orchestrator = new FakeOrchestrator { PreviewId = inputs.Plan.Id };
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var tab = Render(context);
        ShowView(tab, "Briefing");

        // Act
        await Button(tab, "Apply all").ClickAsync(new());

        // Assert
        var prepare = Assert.Single(orchestrator.Requests);
        Assert.Equal((OwnerId, "outlook-1", MailJobKinds.PrepareBriefingCleanup),
            (prepare.OwnerId, prepare.Request.ConnectionAlias, prepare.Request.Kind));
        Assert.Equal(new BriefingCleanupRequest(inputs.Briefing.JobId, inputs.Briefing.Revision, BriefingCleanupScope.All, false),
            Assert.IsType<BriefingCleanupRequest>(prepare.Request.Input));
        Assert.Contains("Preparing the review", tab.Markup);
    }

    [Fact]
    public async Task APreparedBriefingReviewListsOnlyTheProposedMoves()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        var orchestrator = new FakeOrchestrator { PreviewId = inputs.Plan.Id };
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var tab = Render(context);
        await PrepareBriefingCleanupAsync(tab);

        // Act
        ShowPreparedBriefingReview(tab, inputs);

        // Assert
        var review = tab.Find(".briefing-review");
        Assert.Contains("Move to Archive", review.TextContent);
        Assert.Contains("From Receipts", review.TextContent);
        Assert.Contains("Move to Deleted Items", review.TextContent);
        Assert.DoesNotContain("Budget", review.TextContent);
    }

    [Fact]
    public async Task BriefingRailOpensAccountScopedReviewAndOnlyApplyQueuesChanges()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        var orchestrator = new FakeOrchestrator { PreviewId = inputs.Plan.Id };
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var tab = Render(context);
        await PrepareBriefingCleanupAsync(tab);
        ShowPreparedBriefingReview(tab, inputs);
        await tab.Find(".briefing-review").QuerySelectorAll("input")[1].ChangeAsync(new ChangeEventArgs { Value = false });

        // Act
        await Button(tab, "Apply").ClickAsync(new());

        // Assert
        var apply = orchestrator.Requests[1].Request;
        Assert.Equal((MailJobKinds.ApplyCleanupPlan, "outlook-1", inputs.Plan.Id, "updated-digest"),
            (apply.Kind, apply.ConnectionAlias, apply.PreviewJobId, apply.ConfirmationDigest));
    }

    [Fact]
    public async Task BriefingReviewOffersAVerifiedUnsubscribeThatIsOffByDefault()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        var orchestrator = new FakeOrchestrator { PreviewId = inputs.Plan.Id };
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var tab = Render(context);
        await PrepareBriefingCleanupAsync(tab);

        // Act
        ShowPreparedBriefingReview(tab, inputs);

        // Assert
        var choice = tab.Find(".briefing-review label.cleanup-unsubscribe");
        Assert.Contains("Also unsubscribe (one-click, verified for deals.example.test)", choice.TextContent);
        Assert.False(choice.QuerySelector("input")!.HasAttribute("checked"));
        Assert.DoesNotContain("Apply also sends", tab.Find(".briefing-review").TextContent);
    }

    [Fact]
    public async Task ChoosingTheBriefingUnsubscribeExplainsWhatApplySends()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        var orchestrator = new FakeOrchestrator { PreviewId = inputs.Plan.Id };
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var tab = Render(context);
        await PrepareBriefingCleanupAsync(tab);
        ShowPreparedBriefingReview(tab, inputs);

        // Act
        await tab.Find(".briefing-review label.cleanup-unsubscribe input").ChangeAsync(new ChangeEventArgs { Value = true });

        // Assert
        Assert.Contains("Apply also sends 1 one-click unsubscribe request you approved", tab.Find(".briefing-review").TextContent);
    }

    [Fact]
    public async Task BriefingReviewSendsAnUnsubscribeOnlyWhenTheOwnerChoosesIt()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        var orchestrator = new FakeOrchestrator { PreviewId = inputs.Plan.Id };
        await using var context = CreateContext(new FakeInbox(Overview()), orchestrator: orchestrator);
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var tab = Render(context);
        await PrepareBriefingCleanupAsync(tab);
        ShowPreparedBriefingReview(tab, inputs);
        await tab.Find(".briefing-review label.cleanup-unsubscribe input").ChangeAsync(new ChangeEventArgs { Value = true });

        // Act
        await Button(tab, "Apply").ClickAsync(new());

        // Assert
        Assert.Equal("unsubscribe-digest", orchestrator.Requests[1].Request.ConfirmationDigest);
    }

    [Fact]
    public async Task BriefingDestinationSelectsTheRequestedMailbox()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        context.RenderTree.Add<CascadingValue<PaneNavigation>>(p => p.Add(c => c.Value, new(PaneDestination.MailBriefing("gmail-1"), default)));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("page", SectionTab(tab, "Analysis").GetAttribute("aria-current"));
        Assert.Equal("page", RailItem(tab, "Briefing").GetAttribute("aria-current"));
        Assert.Equal((OwnerId, "gmail-1"), Assert.Single(inputs.Reads));
        Assert.DoesNotContain("Sign budget", tab.Markup);
    }

    [Fact]
    public async Task LeavingABriefingLinkForTheInboxTabNavigates()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var navigation = new NavigationHarness(context, PaneDestination.MailBriefing("gmail-1"));
        var tab = navigation.Render();

        // Act
        SectionTab(tab, "Inbox").Click();

        // Assert
        Assert.Equal(new PaneDestination(MailPaneView.PaneId), navigation.Current);
        Assert.Equal("page", SectionTab(tab, "Inbox").GetAttribute("aria-current"));
        Assert.Equal("Inbox", tab.Find("#folder-heading").TextContent);
    }

    [Fact]
    public async Task IncludeAgainOnlyTargetsMessagesWithEditableKeep()
    {
        // Arrange
        var inputs = new FakeBriefing(OwnerId);
        var fyi = inputs.Briefing.Messages.Single(m => m.Id == "fyi") with { Keep = true };
        inputs.Briefing = inputs.Briefing with
        {
            Messages = [fyi, fyi with { Id = "mixed", KeepLocked = true }, fyi with { Id = "locked", KeepLocked = true }],
            Groups = [new("Mixed", "", ["fyi", "mixed"]), new("Locked", "", ["locked"])]
        };
        await using var context = CreateContext(new FakeInbox(Overview()));
        context.Services.AddSingleton<IInboxBriefingInputs>(inputs);
        var tab = Render(context);
        ShowView(tab, "Briefing");

        // Act
        await Button(tab, "Include again").ClickAsync(new());

        // Assert
        var edit = Assert.Single(inputs.Edits);
        Assert.Equal(BriefingEditKind.Include, edit.Kind);
        Assert.Equal(["fyi"], edit.Ids);
    }

    [Fact]
    public async Task AMessageLinkReadsThroughItsMailboxIndependentOfTheLoadedFolder()
    {
        // Arrange
        await using var context = CreateLinkedMessageContext(out var inbox);
        var navigation = new NavigationHarness(context, WorkMessageLink);

        // Act
        var tab = navigation.Render();

        // Assert
        // A plain message link opens in the Inbox tab, without triage status.
        Assert.Equal("Work version", tab.DetailHeading().TextContent);
        Assert.Equal("page", SectionTab(tab, "Inbox").GetAttribute("aria-current"));
        Assert.Empty(tab.DetailHeader().QuerySelectorAll(".status-chip"));
        Assert.Equal([("outlook-1", "same")], inbox.Lookups);
        Assert.Empty(inbox.Handled);
    }

    [Fact]
    public async Task GoingBackFromAMessageLinkToTheListClearsTheSelection()
    {
        // Arrange
        await using var context = CreateLinkedMessageContext(out _);
        var navigation = new NavigationHarness(context, WorkMessageLink);
        var tab = navigation.Render();

        // Act
        navigation.Go(new PaneDestination(MailPaneView.PaneId));

        // Assert
        Assert.NotNull(tab.Find("[data-state=no-selection]"));
    }

    [Fact]
    public async Task GoingForwardToAMessageLinkReopensTheMessage()
    {
        // Arrange
        await using var context = CreateLinkedMessageContext(out _);
        var navigation = new NavigationHarness(context, WorkMessageLink);
        var tab = navigation.Render();
        navigation.Go(new PaneDestination(MailPaneView.PaneId));

        // Act
        navigation.Go(WorkMessageLink);

        // Assert
        Assert.Equal("Work version", tab.DetailHeading().TextContent);
    }

    [Fact]
    public async Task ATriageLinkOpensTheMessageInItsAnalysisFolder()
    {
        // Arrange
        await using var context = CreateLinkedMessageContext(out _);
        var navigation = new NavigationHarness(context, WorkMessageLink);
        var tab = navigation.Render();

        // Act
        navigation.Go(WorkAnalysisLink);

        // Assert
        Assert.Equal("page", SectionTab(tab, "Analysis").GetAttribute("aria-current"));
        Assert.Equal("page", RailItem(tab, "Left alone").GetAttribute("aria-current"));
        Assert.Equal("Left alone · Reply", tab.DetailHeader().QuerySelector(".status-chip")!.TextContent);
    }

    [Fact]
    public async Task ChoosingAnotherFolderLeavesTheMessageLink()
    {
        // Arrange
        await using var context = CreateLinkedMessageContext(out _);
        var navigation = new NavigationHarness(context, WorkAnalysisLink);
        var tab = navigation.Render();

        // Act
        ShowFolder(tab, PaneInboxGroup.NeedsYou);

        // Assert
        Assert.Equal(PaneDestination.MailNeedsYou(), navigation.Current);
    }

    [Fact]
    public async Task SelectingAnAnalysisRowNavigatesToItsAnalysisLink()
    {
        // Arrange
        await using var context = CreateLinkedMessageContext(out _);
        var navigation = new NavigationHarness(context, WorkAnalysisLink);
        var tab = navigation.Render();
        ShowFolder(tab, PaneInboxGroup.NeedsYou);

        // Act
        tab.FindAll(".message-row").Single(row => row.QuerySelector(".row-subject")!.TextContent == "Visible").Click();

        // Assert
        Assert.Equal(PaneDestination.MailAnalysisMessage(Gmail.Alias, "other"), navigation.Current);
        Assert.Equal("Visible", tab.DetailHeading().TextContent);
    }

    [Fact]
    public async Task ReturningToTheInboxTabLeavesAnAnalysisLink()
    {
        // Arrange
        await using var context = CreateLinkedMessageContext(out _);
        var navigation = new NavigationHarness(context, PaneDestination.MailAnalysisMessage(Gmail.Alias, "other"));
        var tab = navigation.Render();

        // Act
        ShowTab(tab, "Inbox");

        // Assert
        Assert.Equal(new PaneDestination(MailPaneView.PaneId), navigation.Current);
    }

    [Fact]
    public async Task SelectingAnInboxRowNavigatesToItsInboxLink()
    {
        // Arrange
        await using var context = CreateLinkedMessageContext(out _);
        var navigation = new NavigationHarness(context, new PaneDestination(MailPaneView.PaneId));
        var tab = navigation.Render();

        // Act
        tab.FindAll(".message-row").Single(row => row.QuerySelector(".row-subject")!.TextContent == "Visible").Click();

        // Assert
        Assert.Equal(PaneDestination.MailMessage(Gmail.Alias, "other"), navigation.Current);
    }

    private static readonly PaneDestination WorkMessageLink = PaneDestination.MailMessage("outlook-1", "same");
    private static readonly PaneDestination WorkAnalysisLink = PaneDestination.MailAnalysisMessage("outlook-1", "same");

    private static BunitContext CreateLinkedMessageContext(out FakeInbox inbox)
    {
        var personal = Message("same", "Personal version", "Reply");
        var work = personal with { MailboxAlias = "outlook-1", Subject = "Work version", IsRead = false };
        // Neither message is on a loaded page, and the list is filtered to another folder.
        var visible = Message("other", "Visible", "Reply");
        inbox = new FakeInbox(Overview((PaneInboxGroup.NeedsYou, [visible])))
        {
            Messages = { [(personal.MailboxAlias, personal.MessageId)] = new(PaneInboxGroup.NeedsYou, personal),
                [(work.MailboxAlias, work.MessageId)] = new(PaneInboxGroup.LeftAlone, work),
                [(visible.MailboxAlias, visible.MessageId)] = new(PaneInboxGroup.NeedsYou, visible) }
        };
        return CreateContext(inbox);
    }

    [Fact]
    public async Task AnUnreadableLinkedMessageIsUnavailable()
    {
        // Arrange
        await using var fixture = new RecoveringLinkFixture();
        var navigation = fixture.Navigation(PaneDestination.MailMessage("outlook-1", fixture.Message.MessageId));

        // Act
        var tab = navigation.Render();

        // Assert
        Assert.Equal("Message unavailable", tab.DetailHeading().TextContent);
    }

    [Fact]
    public async Task ALinkedMessageIsNeverReadFromAnotherMailboxWithTheSameId()
    {
        // Arrange
        await using var fixture = new RecoveringLinkFixture();
        var tab = fixture.Navigation(PaneDestination.MailMessage("outlook-1", fixture.Message.MessageId)).Render();
        var unavailableText = tab.DetailArticle().TextContent;
        fixture.Unavailable = false;

        // Act
        await tab.InvokeAsync(() => fixture.Changes.Publish(OwnerId, MailChangeTopics.Inbox(fixture.Message.MailboxAlias)));

        // Assert
        Assert.Equal(unavailableText, tab.DetailArticle().TextContent);
        Assert.All(fixture.Inbox.Lookups, lookup => Assert.Equal("outlook-1", lookup.Alias));
    }

    [Fact]
    public async Task AnUnavailableLinkedMessageRecoversWhenItCanBeRead()
    {
        // Arrange
        await using var fixture = new RecoveringLinkFixture();
        var navigation = fixture.Navigation(PaneDestination.MailMessage("outlook-1", fixture.Message.MessageId));
        var tab = navigation.Render();
        fixture.Unavailable = false;

        // Act
        navigation.Go(PaneDestination.MailMessage(fixture.Message.MailboxAlias, fixture.Message.MessageId));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("Recovered request", tab.DetailHeading().TextContent));
    }

    [Fact]
    public async Task AMissingLinkedMessageLooksTheSameAsAFailedRead()
    {
        // Arrange
        await using var fixture = new RecoveringLinkFixture();
        var navigation = fixture.Navigation(PaneDestination.MailMessage("outlook-1", fixture.Message.MessageId));
        var tab = navigation.Render();
        var unavailableText = tab.DetailArticle().TextContent;
        fixture.Unavailable = false;

        // Act
        navigation.Go(PaneDestination.MailMessage(fixture.Message.MailboxAlias, "missing"));

        // Assert
        Assert.Equal(unavailableText, tab.DetailArticle().TextContent);
    }

    [Fact]
    public async Task BackToMailFromAMissingLinkedMessageOpensTheMailList()
    {
        // Arrange
        await using var fixture = new RecoveringLinkFixture { Unavailable = false };
        var navigation = fixture.Navigation(PaneDestination.MailMessage(fixture.Message.MailboxAlias, "missing"));
        var tab = navigation.Render();

        // Act
        await PaneButton(tab, "Back to Mail").ClickAsync(new());

        // Assert
        Assert.Equal(new PaneDestination(MailPaneView.PaneId), navigation.Current);
        Assert.Empty(fixture.Inbox.Handled);
    }

    private sealed class RecoveringLinkFixture : IAsyncDisposable
    {
        private readonly BunitContext _context;

        public RecoveringLinkFixture()
        {
            Inbox = new FakeInbox(Overview((PaneInboxGroup.NeedsYou, [])))
            {
                Lookup = key => Unavailable ? throw new TimeoutException()
                    : key == (Message.MailboxAlias, Message.MessageId) ? new(PaneInboxGroup.NeedsYou, Message) : null
            };
            _context = CreateContext(Inbox, changes: Changes);
        }

        public PaneInboxMessage Message { get; } = MailTabTests.Message("retry", "Recovered request", "Reply");
        public bool Unavailable { get; set; } = true;
        public FakeInbox Inbox { get; }
        public FakeOwnerChanges Changes { get; } = new(OwnerId);

        public NavigationHarness Navigation(PaneDestination start) => new(_context, start);

        public ValueTask DisposeAsync() => _context.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkedMessageTheLookupCanNoLongerReadIsUnavailableEvenWhenCached(bool readableMailboxes)
    {
        // Arrange
        await using var context = CreateCachedLinkContext(readableMailboxes);
        var navigation = new NavigationHarness(context, PaneDestination.MailMessage(Gmail.Alias, "gone"));

        // Act
        var tab = navigation.Render();

        // Assert
        Assert.Equal("Message unavailable", tab.DetailHeading().TextContent);
        Assert.DoesNotContain("Cached subject", tab.DetailArticle().TextContent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BackToMailFromACachedButUnreadableLinkOpensTheMailList(bool readableMailboxes)
    {
        // Arrange
        await using var context = CreateCachedLinkContext(readableMailboxes);
        var navigation = new NavigationHarness(context, PaneDestination.MailMessage(Gmail.Alias, "gone"));
        var tab = navigation.Render();

        // Act
        await PaneButton(tab, "Back to Mail").ClickAsync(new());

        // Assert
        Assert.Equal(new PaneDestination(MailPaneView.PaneId), navigation.Current);
    }

    private static BunitContext CreateCachedLinkContext(bool readableMailboxes)
    {
        // The overview still has the message, but it was removed or its mailbox lost read access since.
        var cached = Message("gone", "Cached subject", "Reply");
        var mailboxes = readableMailboxes ? new[] { Gmail } : [Gmail with { CanReadMail = false }];
        return CreateContext(new FakeInbox(Overview([(PaneInboxGroup.NeedsYou, [cached])], mailboxes)));
    }

    [Fact]
    public async Task NeedsYouDestinationOpensTheFolderWithoutASelection()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(Overview((PaneInboxGroup.LeftAlone, [Message("a", "Lunch", "Left alone")]))));
        context.RenderTree.Add<CascadingValue<PaneNavigation>>(p => p.Add(c => c.Value, new(PaneDestination.MailNeedsYou(), default)));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("page", SectionTab(tab, "Analysis").GetAttribute("aria-current"));
        Assert.Equal("page", RailItem(tab, "Needs you").GetAttribute("aria-current"));
        Assert.NotNull(tab.Find("[data-state=no-selection]"));
    }

    [Fact]
    public async Task MailOpensOnAPlainInboxWithSectionTabsInTheCommandBar()
    {
        // Arrange
        await using var context = CreateTriagedInboxContext(out _);

        // Act
        var tab = Render(context);

        // Assert
        // The tabs are buttons in the command bar, which stays visible on a phone while a message is open.
        Assert.Equal(PaneRegion.CommandInfo, tab.RegionOf("mail-tabs"));
        var tabs = tab.FindAll("nav.mail-section-tabs button");
        Assert.Equal(["Inbox", "Analysis"], tabs.Select(button => button.TextContent.Trim()));
        Assert.All(tabs, button => Assert.Equal("button", button.GetAttribute("type")));
        Assert.Equal("page", SectionTab(tab, "Inbox").GetAttribute("aria-current"));
        // Every Inbox message, newest first, without triage folders, labels or counts.
        Assert.Equal(["Weekly newsletter", "Contract to sign", "Lunch photos"],
            tab.FindAll(".message-row .row-subject").Select(subject => subject.TextContent));
        Assert.Equal(["Read", "Unread", "Unread"], tab.FindAll(".message-row .row-read-state").Select(state => state.TextContent));
        Assert.Empty(tab.FindAll(".message-row .row-status"));
        // Rows show the sender's name, or the address when there's no name; the reading pane keeps the full sender.
        Assert.Equal(["sender@example.test", "Riley Chen", "René Dupont"],
            tab.FindAll(".message-row .row-sender").Select(sender => sender.TextContent));
        Assert.Equal("Inbox", tab.Find("#folder-heading").TextContent);
        Assert.Equal("3", tab.RailItem("Inbox").RailCount());
        Assert.DoesNotContain(tab.RailItems().Select(item => item.RailText()), text => text is "Needs you" or "Briefing" or "Cleanup");
        Assert.Null(tab.Shell().Badge);
        Assert.NotNull(tab.Find("nav[aria-label='Mail navigation'] input[type=search]"));
    }

    [Fact]
    public async Task OpeningAnInboxMessageShowsItWithoutAnalysis()
    {
        // Arrange
        await using var context = CreateTriagedInboxContext(out _);
        var tab = Render(context);

        // Act
        tab.FindAll(".message-row").Single(row => row.TextContent.Contains("Contract to sign")).Click();

        // Assert
        Assert.True(tab.Shell().DetailRequest > 0);
        Assert.Equal("Contract to sign", tab.DetailHeading().TextContent);
        Assert.Contains("Unread", tab.DetailHeader().TextContent);
        Assert.Contains("\"Riley Chen\" <riley@example.test>", tab.DetailHeader().TextContent);
        Assert.Empty(tab.FindAll("article[aria-label] > [role=toolbar]"));
        Assert.Empty(tab.DetailHeader().QuerySelectorAll(".status-chip"));
        Assert.DoesNotContain("You were asked to sign.", tab.DetailArticle().TextContent);
    }

    [Fact]
    public async Task TheAnalysisTabShowsTriageFoldersBriefingAndCleanup()
    {
        // Arrange
        await using var context = CreateTriagedInboxContext(out _);
        var tab = Render(context);
        tab.FindAll(".message-row").Single(row => row.TextContent.Contains("Contract to sign")).Click();

        // Act
        SectionTab(tab, "Analysis").Click();

        // Assert
        Assert.Equal("page", SectionTab(tab, "Analysis").GetAttribute("aria-current"));
        Assert.Equal(0, tab.Shell().DetailRequest);
        Assert.Equal("1 need you", tab.Shell().Badge);
        Assert.Equal("page", RailItem(tab, "Needs you").GetAttribute("aria-current"));
        Assert.NotNull(RailItem(tab, "Briefing"));
        Assert.NotNull(RailItem(tab, "Cleanup"));
        Assert.Equal("Take action", tab.Find(".message-row .row-status").TextContent);
        Assert.Contains("Select a message", tab.DetailArticle().TextContent);
    }

    [Fact]
    public async Task OpeningAnAnalysisMessageShowsItsTriageStatusAndActions()
    {
        // Arrange
        await using var context = CreateTriagedInboxContext(out _);
        var tab = Render(context);

        // Act
        Open(tab, PaneInboxGroup.SuggestedCleanup, "Weekly newsletter");

        // Assert
        Assert.True(tab.Shell().DetailRequest > 0);
        Assert.Equal("Suggested cleanup · Suggested: archive", tab.DetailHeader().QuerySelector(".status-chip")!.TextContent);
        Assert.NotNull(PaneButton(tab, "Summarize with Copilot"));
        Assert.NotNull(PaneButton(tab, "Always keep sender"));
    }

    [Fact]
    public async Task ReturningToTheInboxTabClearsTheAnalysisSelection()
    {
        // Arrange
        await using var context = CreateTriagedInboxContext(out var inbox);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.SuggestedCleanup, "Weekly newsletter");

        // Act
        SectionTab(tab, "Inbox").Click();

        // Assert
        Assert.Equal("Inbox", tab.Find("#folder-heading").TextContent);
        Assert.NotNull(tab.Find("[data-state=no-selection]"));
        Assert.Empty(inbox.Handled);
    }

    private static BunitContext CreateTriagedInboxContext(out FakeInbox inbox)
    {
        var contract = Message("a", "Contract to sign", "Take action") with
        {
            Rationale = "You were asked to sign.",
            Sender = "\"Riley Chen\" <riley@example.test>",
        };
        var newsletter = Message("b", "Weekly newsletter", "Suggested: archive") with { ReceivedAtUtc = Now.AddMinutes(-5), IsRead = true };
        var lunch = Message("c", "Lunch photos", "Left alone") with
        {
            ReceivedAtUtc = Now.AddDays(-1),
            Sender = "=?UTF-8?Q?Ren=C3=A9?= =?UTF-8?B?IER1cG9udA==?= <rene@example.test>",
        };
        inbox = new FakeInbox(Overview(
            (PaneInboxGroup.NeedsYou, [contract]),
            (PaneInboxGroup.SuggestedCleanup, [newsletter]),
            (PaneInboxGroup.LeftAlone, [lunch])));
        return CreateContext(inbox);
    }

    [Fact]
    public async Task AnEmptyInboxSaysSoWithoutTriageFolders()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(Overview()));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("Your Inbox is empty.", tab.Find(".empty-folder").TextContent);
        Assert.Equal("0", tab.RailItem("Inbox").RailCount());
        Assert.Equal("Select a message to read it.", tab.DetailArticle().TextContent.Trim());
    }

    [Fact]
    public async Task AnalysisFoldersGroupMessagesByTriageAndTheBadgeCountsThoseThatNeedYou()
    {
        // Arrange
        await using var context = CreateContext(GroupedInbox());
        var tab = Render(context);

        // Act
        ShowTab(tab, "Analysis");

        // Assert
        Assert.Contains("Contract to sign", Group(tab, PaneInboxGroup.NeedsYou));
        Assert.Contains("Weekly newsletter", Group(tab, PaneInboxGroup.SuggestedCleanup));
        Assert.Contains("Lunch photos", Group(tab, PaneInboxGroup.LeftAlone));
        Assert.Contains("Synced 5 min ago", tab.Find(".inbox-mailbox").TextContent);
        Assert.Equal("1 need you", tab.Shell().Badge);
    }

    [Fact]
    public async Task MarkingAMessageHandledChangesOnlyTaylorOsState()
    {
        // Arrange
        var inbox = GroupedInbox();
        await using var context = CreateContext(inbox);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.NeedsYou, "Contract to sign");

        // Act
        await tab.InvokeAsync(() => PaneButton(tab, "Mark handled").Click());

        // Assert
        Assert.Equal((OwnerId, "gmail-1", "a", true), Assert.Single(inbox.Handled));
        Assert.Equal(2, inbox.Queries.Count);
        Assert.Contains("Your mailbox was not changed", tab.Find("[role=status]").TextContent);
    }

    private static FakeInbox GroupedInbox() => new(Overview(
        (PaneInboxGroup.NeedsYou, [Message("a", "Contract to sign", "Take action")]),
        (PaneInboxGroup.SuggestedCleanup, [Message("b", "Weekly newsletter", "Archive")]),
        (PaneInboxGroup.LeftAlone, [Message("c", "Lunch photos", "Left alone")])));

    [Fact]
    public async Task TheInboxPutsCommandsNavigationMessagesAndDetailInSeparateRegions()
    {
        // Arrange
        await using var context = CreateContext(TwoMessageInbox());

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal("Mail", tab.Shell().Title);
        Assert.Equal("Inbox commands", tab.Shell().CommandLabel);
        Assert.Equal(["mail-navigation"], tab.RegionControlIds(PaneRegion.Rail));
        Assert.Equal(["Filters", "Folders", "Tools", "Mailboxes"],
            tab.FindAll("nav[aria-label='Mail navigation'] h3").Select(title => title.TextContent));
        Assert.Equal(["inbox-list"], tab.RegionControlIds(PaneRegion.Main));
        Assert.NotNull(tab.Find(".message-list"));
        Assert.Equal(["reading-pane"], tab.RegionControlIds(PaneRegion.Detail));
        Assert.NotNull(tab.DetailArticle());
        Assert.Equal(["mail-tabs"], tab.Shell().Controls.Where(control => control.Region == PaneRegion.CommandInfo).Select(control => control.Id));
        Assert.NotNull(tab.Find("nav[aria-label='Mail navigation'] input[type=search]"));
        Assert.Equal("All mailboxes", tab.Shell().RailSummary);
        // The Inbox tab and list header name the section, so the title doesn't repeat it.
        Assert.Equal("Mail", tab.Shell().CommandTitle);
        Assert.NotNull(tab.Find("nav[aria-label='Mail navigation'] .inbox-mailbox button"));
        Assert.Equal("page", RailItem(tab, "Inbox").GetAttribute("aria-current"));
    }

    [Fact]
    public async Task TheAnalysisTabLabelsItsCommandsAndKeepsSettingsAndRowActionsOut()
    {
        // Arrange
        await using var context = CreateContext(TwoMessageInbox());
        var tab = Render(context);

        // Act
        ShowTab(tab, "Analysis");

        // Assert
        Assert.Equal("Analysis commands", tab.Shell().CommandLabel);
        Assert.Equal("Needs you · All mailboxes", tab.Shell().RailSummary);
        Assert.Equal("page", RailItem(tab, "Needs you").GetAttribute("aria-current"));
        Assert.Empty(tab.FindAll(".cleanup-mailbox"));
        Assert.DoesNotContain(tab.FindAll("button"), button => button.TextContent.Trim() == "Use WorkIQ");
        // Rows are plain items with no actions; actions appear in the reading pane for the selected message.
        Assert.Empty(tab.FindAll(".message-list button button"));
        Assert.Contains("Select a message", tab.DetailArticle().TextContent);
    }

    [Fact]
    public async Task SelectingANeedsYouMessageShowsItsActionsInTheReadingPane()
    {
        // Arrange
        await using var context = CreateContext(TwoMessageInbox());
        var tab = Render(context);

        // Act
        Open(tab, PaneInboxGroup.NeedsYou, "Contract to sign");

        // Assert
        Assert.Equal("true", tab.Find(".message-row[aria-current]").GetAttribute("aria-current"));
        Assert.Equal("Contract to sign", tab.DetailHeading().TextContent);
        Assert.NotNull(PaneButton(tab, "Mark handled"));
        Assert.Empty(tab.DetailArticle().QuerySelectorAll("button.keep-sender"));
    }

    [Fact]
    public async Task OpeningAnotherFolderClearsTheSelectedMessage()
    {
        // Arrange
        await using var context = CreateContext(TwoMessageInbox());
        var tab = Render(context);
        Open(tab, PaneInboxGroup.NeedsYou, "Contract to sign");

        // Act
        ShowFolder(tab, PaneInboxGroup.SuggestedCleanup);

        // Assert
        Assert.Empty(tab.FindAll("article[aria-label] > header"));
    }

    [Fact]
    public async Task SettingsOpenInTheirOwnViewWithoutTheMessageList()
    {
        // Arrange
        var inbox = TwoMessageInbox();
        await using var context = CreateContext(inbox);
        var tab = Render(context);

        // Act
        ShowView(tab, "Settings");

        // Assert
        Assert.Empty(tab.FindAll(".message-list"));
        Assert.Empty(tab.FindAll("input[type=search]"));
        Assert.NotNull(Button(tab, "Use WorkIQ"));
        Assert.Empty(inbox.Handled);
    }

    private static FakeInbox TwoMessageInbox() => new(Overview(
        (PaneInboxGroup.NeedsYou, [Message("a", "Contract to sign", "Take action")]),
        (PaneInboxGroup.SuggestedCleanup, [Message("b", "Weekly newsletter", "Archive")])));

    [Fact]
    public async Task ReadingAMessageKeepsItsFolderAndFilterToReturnTo()
    {
        // Arrange
        const string subject = "A synthetic newsletter with a long subject that must be readable after opening the row";
        var inbox = new FakeInbox(Overview((PaneInboxGroup.SuggestedCleanup, [Message("a", subject, "Archive")])));
        await using var context = CreateContext(inbox);
        var tab = Render(context);
        await tab.Find("input[type=search]").InputAsync("newsletter");

        // Act
        Open(tab, PaneInboxGroup.SuggestedCleanup, subject);

        // Assert
        var shell = tab.Shell();
        Assert.True(shell.DetailRequest > 0);
        Assert.Equal("Back to messages", shell.BackLabel);
        Assert.Equal("Suggested cleanup · All mailboxes", shell.RailSummary);
        Assert.Equal(subject, tab.DetailHeading().TextContent);
        Assert.Equal("newsletter", tab.Find("input[type=search]").GetAttribute("value"));
        Assert.Contains(subject, tab.Find(".message-row[aria-current=true]").TextContent);
    }

    [Theory]
    [InlineData("Mark handled", "The change could not be saved. Try again.")]
    [InlineData("Summarize with Copilot", "Could not summarize that message. Sync the mailbox and try again.")]
    public async Task ActionFailuresAreShownWithoutLeavingTheMessage(string action, string notice)
    {
        // Arrange
        var inbox = new FakeInbox(Overview((PaneInboxGroup.NeedsYou, [Message("a", "Contract to sign", "Take action")])))
        {
            OnHandled = _ => throw new TimeoutException(),
        };
        var orchestrator = new FakeOrchestrator { QueueFailure = new InvalidOperationException() };
        await using var context = CreateContext(inbox, orchestrator: orchestrator);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.NeedsYou, "Contract to sign");

        // Act
        await PaneButton(tab, action).ClickAsync(new());

        // Assert
        Assert.True(tab.Shell().DetailRequest > 0);
        Assert.Equal("Contract to sign", tab.DetailHeading().TextContent);
        Assert.Equal(PaneRegion.CommandInfo, tab.RegionOf("inbox-status"));
        Assert.Equal(notice, tab.Find("[data-state=inbox-status][role=status]").TextContent.Trim());
    }

    [Fact]
    public async Task TheMessageListIsVirtualizedAndOnlyLoadsWhatItShows()
    {
        // Arrange
        const int total = 1000;
        var all = Enumerable.Range(0, total).Select(i => Message($"m{i}", $"Message {i}", "Read")).ToArray();
        var inbox = new FakeInbox(PaneInboxOverview.Empty)
        {
            Respond = query =>
            {
                var limit = query.Limits.GetValueOrDefault(PaneInboxGroup.NeedsYou, 25);
                return new([Gmail], [new PaneInboxPage(PaneInboxGroup.NeedsYou, total, all.Take(limit).ToArray())], total);
            }
        };
        await using var context = CreateContext(inbox);
        var tab = Render(context);

        // Act
        ShowTab(tab, "Analysis");

        // Assert
        var rows = tab.FindAll(".message-list .message-row:not(.placeholder)");
        Assert.NotEmpty(rows);
        Assert.True(rows.Count < total, $"Rendered {rows.Count} of {total} rows.");
        Assert.Equal("Message 0", rows[0].QuerySelector(".row-subject")!.TextContent);
        var limits = inbox.Queries.Select(q => q.Query.Limits.GetValueOrDefault(PaneInboxGroup.NeedsYou, inbox.PageSize)).ToArray();
        Assert.All(limits, limit => Assert.Equal(0, limit % inbox.PageSize));
        Assert.True(limits.Max() < total, $"Loaded {limits.Max()} of {total} messages.");
        Assert.Equal(total.ToString(), tab.Find(".folder-header .pill").TextContent);
    }

    [Fact]
    public async Task InboxRefreshUpdatesVisibleRowsWithoutReplacingTheFolderControl()
    {
        // Arrange
        var fixture = new RefreshingInbox();
        await using var context = CreateContext(fixture.Inbox, changes: fixture.Changes);
        var tab = Render(context);
        ShowTab(tab, "Analysis");
        var list = tab.FindComponent<MessageList>().Instance;
        Open(tab, PaneInboxGroup.NeedsYou, "Before refresh");
        fixture.Current = fixture.Current with { Subject = "After refresh" };

        // Act
        await tab.InvokeAsync(() => fixture.Changes.Publish(OwnerId, MailChangeTopics.Inbox(Gmail.Alias)));

        // Assert
        tab.WaitForAssertion(() =>
        {
            Assert.Same(list, tab.FindComponent<MessageList>().Instance);
            Assert.Contains("After refresh", tab.Find(".message-row[aria-current=true]").TextContent);
            Assert.Equal("After refresh", tab.DetailHeading().TextContent);
        });
    }

    [Fact]
    public async Task OpeningAnotherFolderReplacesTheFolderControlAndClearsTheSelection()
    {
        // Arrange
        var fixture = new RefreshingInbox();
        await using var context = CreateContext(fixture.Inbox, changes: fixture.Changes);
        var tab = Render(context);
        ShowTab(tab, "Analysis");
        var list = tab.FindComponent<MessageList>().Instance;
        Open(tab, PaneInboxGroup.NeedsYou, "Before refresh");

        // Act
        ShowFolder(tab, PaneInboxGroup.LeftAlone);

        // Assert
        Assert.NotSame(list, tab.FindComponent<MessageList>().Instance);
        Assert.Contains("Select a message", tab.DetailArticle().TextContent);
    }

    private sealed class RefreshingInbox
    {
        public RefreshingInbox() =>
            Inbox = new FakeInbox(PaneInboxOverview.Empty) { Respond = _ => Overview((PaneInboxGroup.NeedsYou, [Current])) };

        public PaneInboxMessage Current { get; set; } = Message("a", "Before refresh", "Take action");
        public FakeInbox Inbox { get; }
        public FakeOwnerChanges Changes { get; } = new(OwnerId);
    }

    [Fact]
    public async Task DisposingTheMailControllerCancelsAnInFlightReadingAction()
    {
        // Arrange
        var inbox = new FakeInbox(Overview((PaneInboxGroup.NeedsYou, [Message("a", "Pending message", "Take action")])));
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        inbox.OnHandled = async ct =>
        {
            started.TrySetResult(ct);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return true;
        };
        await using var context = CreateContext(inbox);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.NeedsYou, "Pending message");
        var pending = PaneButton(tab, "Mark handled").ClickAsync(new());
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Act
        var cancelledBeforeDisposal = token.IsCancellationRequested;
        await context.DisposeComponentsAsync();

        // Assert
        Assert.False(cancelledBeforeDisposal);
        Assert.True(token.IsCancellationRequested);
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(inbox.Queries);
    }

    [Fact]
    public async Task AnInboxLoadThatFinishesAfterANewerOneIsDiscarded()
    {
        // Arrange
        var older = new TaskCompletionSource<PaneInboxOverview>();
        var newer = new TaskCompletionSource<PaneInboxOverview>();
        var state = CreateInboxState(new Queue<TaskCompletionSource<PaneInboxOverview>>([older, newer]));
        var olderLoad = state.LoadAsync();
        state.Filter.Search = "lunch";
        var newerLoad = state.ApplyFiltersAsync();
        newer.SetResult(Overview((PaneInboxGroup.NeedsYou, [Message("b", "Lunch photos", "Read")])));
        await newerLoad;

        // Act
        older.SetResult(Overview((PaneInboxGroup.NeedsYou, [Message("a", "Contract to sign", "Take action")])));
        await olderLoad;

        // Assert
        Assert.Equal("Lunch photos", Assert.Single(state.Overview.Group(PaneInboxGroup.NeedsYou).Messages).Subject);
    }

    [Fact]
    public async Task ACancelledInboxLoadLeavesTheStateAlone()
    {
        // Arrange
        // A load whose request was cancelled, such as a list scroll that was superseded, leaves the state alone.
        var loaded = new TaskCompletionSource<PaneInboxOverview>();
        loaded.SetResult(Overview((PaneInboxGroup.NeedsYou, [Message("b", "Lunch photos", "Read")])));
        var pending = new Queue<TaskCompletionSource<PaneInboxOverview>>([loaded]);
        var state = CreateInboxState(pending);
        await state.LoadAsync();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var stale = new TaskCompletionSource<PaneInboxOverview>();
        stale.SetCanceled(cancelled.Token);
        pending.Enqueue(stale);

        // Act
        await state.LoadAsync(cancelled.Token);

        // Assert
        Assert.Equal("Lunch photos", Assert.Single(state.Overview.Group(PaneInboxGroup.NeedsYou).Messages).Subject);
        Assert.Null(state.Message);
    }

    [Theory]
    [InlineData(false, "Unread")]
    [InlineData(true, "Read")]
    public async Task MessageRowsTellScreenReadersWhetherTheyHaveBeenRead(bool isRead, string state)
    {
        // Arrange
        await using var context = new BunitContext();

        // Act
        var row = context.Render<MessageListItem>(parameters => parameters
            .Add(p => p.Message, Message("a", "Contract to sign", "Take action") with { IsRead = isRead })
            .Add(p => p.Now, Now));

        // Assert
        Assert.Equal(state, row.Find(".row-read-state.visually-hidden").TextContent);
        Assert.Equal(!isRead, row.Find(".message-row").ClassList.Contains("unread"));
    }

    [Fact]
    public async Task ASelectedMessageIsSummarizedThroughTheOrchestrator()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var inbox = new FakeInbox(Overview((PaneInboxGroup.NeedsYou, [Message("a", "Contract to sign", "Take action")])));
        await using var context = CreateContext(inbox, orchestrator: orchestrator);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.NeedsYou, "Contract to sign");

        // Act
        await tab.InvokeAsync(() => PaneButton(tab, "Summarize with Copilot").Click());

        // Assert
        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal((MailJobKinds.SummarizeMessages, "gmail-1", "a"), (request.Kind, request.ConnectionAlias, request.MessageId));
        Assert.Empty(inbox.Handled);
    }

    [Fact]
    public async Task MailDisclosesWhatCopilotReceivesBeforeAnyMailIsSent()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var inbox = new FakeInbox(Overview((PaneInboxGroup.NeedsYou, [Message("a", "Contract to sign", "Take action")])));
        await using var context = CreateContext(inbox, orchestrator: orchestrator);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains(CopilotDisclosure.MailData, tab.Find(".copilot-disclosure").TextContent);
        Assert.Empty(orchestrator.Requests);
    }

    [Theory]
    [InlineData(WorkItemStatus.Queued, "", ".message-summary", "Queued for Copilot")]
    [InlineData(WorkItemStatus.Running, "", ".message-summary", "Summarizing with Copilot")]
    [InlineData(WorkItemStatus.Failed, "Copilot isn't configured.", ".message-summary .sync-error", "Copilot isn't configured.")]
    [InlineData(WorkItemStatus.Reconnect, "Reconnect your mailbox in Accounts.", ".message-summary", "Open Accounts to reconnect")]
    public async Task AnUnfinishedOrFailedSummaryShowsItsStateInline(WorkItemStatus status, string message, string selector,
        string expected)
    {
        // Arrange
        await using var summary = await SummarizeAsync();
        var job = Job(summary.RequestId, MailJobKinds.SummarizeMessages, "gmail-1", status) with { Message = message };

        // Act
        summary.Tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(job)));

        // Assert
        Assert.Contains(expected, summary.Tab.Find(selector).TextContent);
    }

    [Fact]
    public async Task ACompletedSummaryIsShownAsAGeneratedCardWithoutTheRawMessage()
    {
        // Arrange
        await using var summary = await SummarizeAsync();
        var completed = CompletedSummary(summary.RequestId);

        // Act
        summary.Tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(completed)));

        // Assert
        var card = summary.Tab.Find(".message-summary[role=status] .copilot-output");
        Assert.Equal("Generated by Copilot", card.GetAttribute("aria-label"));
        Assert.Contains("Generated by Copilot", card.QuerySelector(".generated-label")!.TextContent);
        Assert.Equal("Asks for a signature by Friday.", card.QuerySelector(".generated-summary")!.TextContent);
        var next = Assert.Single(card.QuerySelectorAll(".generated-recommendations li"));
        Assert.Contains("Sign the contract.", next.TextContent);
        Assert.Contains("Why: The sender needs it by Friday.", next.TextContent);
        Assert.Contains("Suggestions only", card.TextContent);
        // The raw message stays outside the generated card.
        Assert.DoesNotContain("Contract to sign", card.TextContent);
    }

    [Fact]
    public async Task ASummaryWithCardsShowsThemAndKeepsTheReasonOfAnInvalidRecommendationCard()
    {
        // Arrange
        await using var summary = await SummarizeAsync();
        var carded = CardedSummary(summary.RequestId);

        // Act
        summary.Tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(carded)));

        // Assert
        var card = summary.Tab.Find(".message-summary .copilot-output");
        Assert.Empty(card.QuerySelectorAll(".generated-summary"));
        Assert.Equal(["Signature needed", "Sign it"], card.QuerySelectorAll(".adaptive-card h3").Select(heading => heading.TextContent));
        Assert.Contains("Why: They review contracts.", card.QuerySelectorAll(".generated-recommendations li")[1].TextContent);
        Assert.Contains("only when you choose one of their actions", card.QuerySelector(".generated-note")!.TextContent);
    }

    [Fact]
    public async Task AnInvalidResultCardReplacesTheShownCardWithTheSummaryText()
    {
        // Arrange
        await using var summary = await SummarizeAsync();
        var carded = CardedSummary(summary.RequestId);
        summary.Tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(carded)));
        var shown = summary.Tab.FindAll(".message-summary .adaptive-card h3").Select(heading => heading.TextContent).ToArray();

        // Act
        summary.Tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(carded with { ResultCardJson = JobCards.Invalid })));

        // Assert
        Assert.Contains("Signature needed", shown);
        Assert.Equal("Asks for a signature by Friday.", summary.Tab.Find(".message-summary .generated-summary").TextContent);
        Assert.DoesNotContain("Signature needed",
            summary.Tab.FindAll(".message-summary .adaptive-card h3").Select(heading => heading.TextContent));
    }

    private static async Task<RequestedSummary> SummarizeAsync()
    {
        var orchestrator = new FakeOrchestrator();
        var inbox = new FakeInbox(Overview((PaneInboxGroup.NeedsYou, [Message("a", "Contract to sign", "Take action")])));
        var context = CreateContext(inbox, orchestrator: orchestrator);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.NeedsYou, "Contract to sign");
        await tab.InvokeAsync(() => PaneButton(tab, "Summarize with Copilot").Click());
        return new(context, tab, Assert.Single(orchestrator.Requests).Request.Id);
    }

    private static WorkItemProgress CompletedSummary(string id) =>
        Job(id, MailJobKinds.SummarizeMessages, "gmail-1", WorkItemStatus.Completed) with
        {
            Summaries = [new TabSummary("summary", "Summary", "Asks for a signature by Friday.")],
            Recommendations = [new RecommendationItem("next", "Sign the contract.", "The sender needs it by Friday.", 1, "mail")]
        };

    private static WorkItemProgress CardedSummary(string id)
    {
        var completed = CompletedSummary(id);
        return completed with
        {
            ResultCardJson = JobCards.Json("Signature needed"),
            Recommendations =
            [
                completed.Recommendations[0] with { CardJson = JobCards.Json("Sign it") },
                new RecommendationItem("other", "Forward to legal.", "They review contracts.", 1, "mail") { CardJson = JobCards.Invalid },
            ],
        };
    }

    private sealed record RequestedSummary(BunitContext Context, IRenderedComponent<MailTab> Tab, string RequestId) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Context.DisposeAsync();
    }

    [Fact]
    public async Task AThreadSummaryIsNotOfferedForASingleMessage()
    {
        // Arrange
        await using var context = CreateContext(ThreadInbox());
        var tab = Render(context);

        // Act
        Open(tab, PaneInboxGroup.NeedsYou, "Single");

        // Assert
        Assert.Empty(tab.DetailArticle().QuerySelectorAll("button.summarize-thread"));
    }

    [Fact]
    public async Task SummarizingAThreadWithSeveralSyncedRepliesQueuesAThreadSummary()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(ThreadInbox(), orchestrator: orchestrator);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.NeedsYou, "Contract to sign");

        // Act
        await tab.InvokeAsync(() => PaneButton(tab, "Summarize thread (3)").Click());

        // Assert
        var (_, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal((MailJobKinds.SummarizeMessages, "gmail-1", "a", true, "Summarize thread"),
            (request.Kind, request.ConnectionAlias, request.MessageId, request.Thread, request.Title));
    }

    private static FakeInbox ThreadInbox() => new(Overview((PaneInboxGroup.NeedsYou,
        [Message("a", "Contract to sign", "Take action") with { ThreadCount = 3 }, Message("b", "Single", "Read")])));

    [Fact]
    public async Task ThePlainInboxListPagesTheWholeInbox()
    {
        // Arrange
        var message = Message("a", "Contract to sign", "Take action");
        var page = new PaneInboxPage(PaneInboxGroup.NeedsYou, 30, [message]);
        var inbox = new FakeInbox(new PaneInboxOverview([Gmail], [page], 30) { Inbox = new(40, [message]) });
        await using var context = CreateContext(inbox);

        // Act
        var tab = Render(context);

        // Assert
        Assert.Equal(2 * inbox.PageSize, inbox.Queries[^1].Query.InboxLimit);
        Assert.Equal("40", tab.Find(".folder-header .pill").TextContent);
    }

    [Fact]
    public async Task FiltersAndScrollingAreSentToTheInboxQuery()
    {
        // Arrange
        var message = Message("a", "Contract to sign", "Take action");
        var page = new PaneInboxPage(PaneInboxGroup.NeedsYou, 30, [message]);
        var inbox = new FakeInbox(new PaneInboxOverview([Gmail], [page], 30) { Inbox = new(40, [message]) });
        await using var context = CreateContext(inbox);
        var tab = Render(context);
        ShowTab(tab, "Analysis");
        await tab.InvokeAsync(() => tab.Find("input[type=search]").Input("lunch"));
        await tab.InvokeAsync(() => tab.Find("input[type=checkbox]").Change(true));

        // Act
        await tab.InvokeAsync(() => tab.FindAll("select")[1].Change("sender"));

        // Assert
        var query = inbox.Queries[^1];
        Assert.All(inbox.Queries, q => Assert.Equal(OwnerId, q.OwnerId));
        Assert.Equal("lunch", query.Query.Search);
        Assert.True(query.Query.UnreadOnly);
        Assert.Equal(PaneInboxSort.Sender, query.Query.Sort);
        // The virtualized list asked for rows past the one loaded, so the folder's limit grew by whole pages to cover them.
        Assert.Equal(2 * inbox.PageSize, query.Query.Limits[PaneInboxGroup.NeedsYou]);
        Assert.Empty(tab.FindAll("button.show-older"));
    }

    [Fact]
    public async Task APendingQueueResultIsDroppedAfterTheSelectedMailboxChanges()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var started = new TaskCompletionSource<TabWorkRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<WorkItemProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        orchestrator.QueueResult = request =>
        {
            started.TrySetResult(request);
            return result.Task;
        };
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty), orchestrator: orchestrator);
        var tab = Render(context);
        ShowView(tab, "Settings");
        Task click = Task.CompletedTask;
        await tab.InvokeAsync(() => { click = Button(tab, "Sync and classify").ClickAsync(new()); });
        var request = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await tab.InvokeAsync(() => Button(tab, "Use personal").Click());

        // Act
        result.SetResult(new(request.Id, request.Source, request.Title, WorkItemStatus.Queued, 0, "Queued", Now, [], [],
            request.Kind, request.ConnectionAlias));
        await click;

        // Assert
        Assert.Equal("workiq", request.ConnectionAlias);
        Assert.Equal("personal", tab.Find(".mailbox-status .pill").TextContent);
        Assert.Empty(tab.FindAll("[role=status]"));
    }

    [Fact]
    public async Task UndoReturnsAHandledMessageToTheNeedsYouList()
    {
        // Arrange
        var message = Message("a", "Contract to sign", "Take action");
        var handled = false;
        var inbox = new FakeInbox(PaneInboxOverview.Empty)
        {
            Respond = _ => handled
                ? Overview((PaneInboxGroup.LeftAlone, [message with { StatusLabel = "Handled", HandledAtUtc = Now }]))
                : Overview((PaneInboxGroup.NeedsYou, [message])),
            OnHandled = _ =>
            {
                handled = !handled;
                return Task.FromResult(true);
            }
        };
        await using var context = CreateContext(inbox);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.NeedsYou, message.Subject);
        await PaneButton(tab, "Mark handled").ClickAsync(new());
        tab.WaitForState(() => tab.DetailHeader().QuerySelector(".status-chip")!.TextContent.Contains("Handled"));

        // Act
        await PaneButton(tab, "Undo").ClickAsync(new());

        // Assert
        Assert.Contains(message.Subject, Group(tab, PaneInboxGroup.NeedsYou));
        Assert.Equal([true, false], inbox.Handled.Select(change => change.Item4));
        Assert.Contains("Your mailbox was not changed", tab.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task AFailedInboxReadRecoversOnTheNextPollWithoutAnInboxChange()
    {
        // Arrange
        var available = false;
        var inbox = new FakeInbox(PaneInboxOverview.Empty)
        {
            Respond = _ => available
                ? Overview((PaneInboxGroup.LeftAlone, [Message("a", "Contract to sign", "Left alone")]))
                : throw new TimeoutException()
        };
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(inbox, changes: changes);
        var tab = Render(context);
        tab.WaitForState(() => tab.Markup.Contains("temporarily unavailable"));
        available = true;

        // Act
        await tab.InvokeAsync(changes.Poll);

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("1", tab.RailItem("Inbox").RailCount()));
        Assert.DoesNotContain("could not be refreshed", tab.Markup);
    }

    [Fact]
    public async Task SettingsShowTheSavedMailboxSelection()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty), new FakeSelection(new("workiq", "Selected workiq.")));
        var tab = Render(context);

        // Act
        ShowView(tab, "Settings");

        // Assert
        Assert.Equal("workiq", tab.Find(".mailbox-status .pill").TextContent);
        Assert.True(Button(tab, "Use WorkIQ").HasAttribute("disabled"));
    }

    [Fact]
    public async Task ChoosingAMailboxSavesTheSelection()
    {
        // Arrange
        var selection = new FakeSelection(new("workiq", "Selected workiq."));
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty), selection);
        var tab = Render(context);
        ShowView(tab, "Settings");

        // Act
        await tab.InvokeAsync(() => Button(tab, "Use personal").Click());

        // Assert
        Assert.Equal((OwnerId, "personal", Now), Assert.Single(selection.Selected));
        Assert.Contains("Selected personal.", tab.Markup);
    }

    [Fact]
    public async Task SelectingAMailboxIsExplicitAndScopesQueuedJobs()
    {
        // Arrange
        var selection = new FakeSelection(new("workiq", "Selected workiq."));
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty), selection, orchestrator);
        var tab = Render(context);
        ShowView(tab, "Settings");
        await tab.InvokeAsync(() => Button(tab, "Use personal").Click());

        // Act
        await tab.InvokeAsync(() => Button(tab, "Summarize").Click());

        // Assert
        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal(("mail", MailJobKinds.SummarizeMessages, "personal"), (request.Source, request.Kind, request.ConnectionAlias));
        Assert.Contains("Summarize mail: Queued", tab.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task ASelectionCannotStartWhileRestoringTheSavedMailbox()
    {
        // Arrange
        var restored = new TaskCompletionSource<MailboxSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new FakeSelection(null) { PendingLoad = restored.Task };
        var state = CreateProviderSelection(store);
        _ = state.LoadAsync();

        // Act
        await state.SelectAsync("personal");

        // Assert
        Assert.False(state.CanSelect);
        Assert.Empty(store.Selected);
    }

    [Fact]
    public async Task RestoringTheSavedMailboxSelectsItAndAllowsSelection()
    {
        // Arrange
        var restored = new TaskCompletionSource<MailboxSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = CreateProviderSelection(new FakeSelection(null) { PendingLoad = restored.Task });
        var loading = state.LoadAsync();

        // Act
        restored.SetResult(new("workiq", "Selected workiq."));
        await loading;

        // Assert
        Assert.True(state.CanSelect);
        Assert.Equal("workiq", state.SelectedAlias);
    }

    [Fact]
    public async Task AMailboxCanBeSelectedAfterTheSavedOneIsRestored()
    {
        // Arrange
        var restored = new TaskCompletionSource<MailboxSelection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = CreateProviderSelection(new FakeSelection(null) { PendingLoad = restored.Task });
        var loading = state.LoadAsync();
        restored.SetResult(new("workiq", "Selected workiq."));
        await loading;

        // Act
        await state.SelectAsync("personal");

        // Assert
        Assert.Equal("personal", state.SelectedAlias);
    }

    [Fact]
    public async Task ASelectionInFlightDoesNotQueueJobsForTheOldMailbox()
    {
        // Arrange
        var saved = new TaskCompletionSource<MailboxSelection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new FakeSelection(new("workiq", "Selected workiq.")) { Pending = saved.Task };
        var jobs = new FakeOrchestrator();
        var state = CreateProviderSelection(store, jobs);
        await state.LoadAsync();
        _ = state.SelectAsync("personal");
        await state.SelectAsync("workiq");

        // Act
        await state.QueueAsync(MailJobKinds.SummarizeMessages, "Summarize mail");

        // Assert
        Assert.Empty(jobs.Requests);
        Assert.Equal("personal", Assert.Single(store.Selected).Item2);
    }

    [Fact]
    public async Task AFinishedSelectionQueuesJobsForTheNewMailbox()
    {
        // Arrange
        var saved = new TaskCompletionSource<MailboxSelection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new FakeSelection(new("workiq", "Selected workiq.")) { Pending = saved.Task };
        var jobs = new FakeOrchestrator();
        var state = CreateProviderSelection(store, jobs);
        await state.LoadAsync();
        var selecting = state.SelectAsync("personal");
        await state.SelectAsync("workiq");
        await state.QueueAsync(MailJobKinds.SummarizeMessages, "Summarize mail");
        saved.SetResult(new("personal", "Selected personal."));
        await selecting;

        // Act
        await state.QueueAsync(MailJobKinds.SummarizeMessages, "Summarize mail");

        // Assert
        Assert.Equal("personal", Assert.Single(jobs.Requests).Request.ConnectionAlias);
    }

    [Fact]
    public async Task WithoutASelectionMailboxJobsStayDisabled()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty), new FakeSelection(null));
        var tab = Render(context);

        // Act
        ShowView(tab, "Settings");

        // Assert
        Assert.Contains("Choose a mailbox to continue.", tab.Markup);
        Assert.True(Button(tab, "Sync and classify").HasAttribute("disabled"));
        Assert.True(Button(tab, "Summarize").HasAttribute("disabled"));
    }

    [Fact]
    public async Task SyncNowQueuesAnOwnerScopedJob()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([Gmail], [], 0)), orchestrator: orchestrator);
        var tab = Render(context);

        // Act
        await tab.InvokeAsync(() => Button(tab, "Sync Alice Gmail").Click());

        // Assert
        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal(("mail", MailJobKinds.SyncInbox, "gmail-1", "Sync Alice Gmail"),
            (request.Source, request.Kind, request.ConnectionAlias, request.Title));
        Assert.Contains("Sync Alice Gmail: Queued.", tab.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task ARunningSyncDisablesSyncNowWithoutReloadingTheInbox()
    {
        // Arrange
        var inbox = new FakeInbox(new PaneInboxOverview([Gmail], [], 0));
        await using var context = CreateContext(inbox);
        var tab = Render(context);
        var loads = inbox.Queries.Count;

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(
            Job("sync", MailJobKinds.SyncInbox, "gmail-1", WorkItemStatus.Running))));

        // Assert
        // A running sync disables the button; the saved Inbox reloads when the sync saves mail, not on job progress.
        Assert.Equal(loads, inbox.Queries.Count);
        Assert.True(Button(tab, "Sync Alice Gmail").HasAttribute("disabled"));
        Assert.Equal("Syncing…", Button(tab, "Sync Alice Gmail").GetAttribute("title"));
    }

    [Fact]
    public async Task MailSavedByASyncReloadsTheInbox()
    {
        // Arrange
        var inbox = new FakeInbox(new PaneInboxOverview([Gmail], [], 0));
        var changes = new FakeOwnerChanges(OwnerId);
        await using var context = CreateContext(inbox, changes: changes);
        var tab = Render(context);
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(
            Job("sync", MailJobKinds.SyncInbox, "gmail-1", WorkItemStatus.Running))));
        var loads = inbox.Queries.Count;

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, MailChangeTopics.Inbox("gmail-1")));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(loads + 1, inbox.Queries.Count));
    }

    [Fact]
    public async Task CleanupStaysOffUntilTheAccountExplicitlyEnablesIt()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([Gmail], [], 0)), cleanup: CleanupWithoutMoveAccess());
        var tab = Render(context);

        // Act
        ShowView(tab, "Cleanup");

        // Assert
        Assert.Equal("Add move mail access", tab.Find(".cleanup-mailbox a").TextContent);
        Assert.Empty(tab.FindAll("button.prepare-cleanup"));
        Assert.Empty(tab.FindAll("button.review-cleanup"));
    }

    [Fact]
    public async Task KeepRulesCanBeResetWhileCleanupIsOff()
    {
        // Arrange
        // Keep rules are Taylor OS state, so they can still be forgotten or reset while cleanup is off.
        var cleanup = CleanupWithoutMoveAccess();
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([Gmail], [], 0)), cleanup: cleanup);
        var tab = Render(context);
        ShowView(tab, "Cleanup");

        // Act
        await tab.InvokeAsync(() => tab.Find("button.reset-preferences").Click());

        // Assert
        Assert.Equal(["reset gmail-1"], cleanup.Calls);
    }

    [Fact]
    public async Task CleanupChatShowsSavedInstructionsAndKeepsSendDisabledUntilARequestIsTyped()
    {
        // Arrange
        await using var context = CreateCleanupChatContext(new FakeOrchestrator());
        var tab = Render(context);

        // Act
        ShowView(tab, "Cleanup");

        // Assert
        Assert.Contains("Keep mail from my bank.", tab.Find(".cleanup-instructions").TextContent);
        Assert.Contains("only three read-only", tab.Find(".cleanup-chat .copilot-disclosure").TextContent);
        Assert.True(tab.Find("button.send-cleanup-chat").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AskingCopilotQueuesAChatTurnWithEarlierRequests()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateCleanupChatContext(orchestrator);
        var tab = Render(context);
        ShowView(tab, "Cleanup");
        tab.Find("textarea.cleanup-request-input").Input("Archive newsletters.");
        await tab.InvokeAsync(() => tab.Find("button.send-cleanup-chat").Click());
        tab.Find("textarea.cleanup-request-input").Input("Also old receipts.");

        // Act
        await tab.InvokeAsync(() => tab.Find("button.send-cleanup-chat").Click());

        // Assert
        Assert.Equal(2, orchestrator.Requests.Count);
        var (owner, request) = orchestrator.Requests[1];
        Assert.Equal((OwnerId, MailJobKinds.AgenticCleanupTurn, "gmail-1"), (owner, request.Kind, request.ConnectionAlias));
        var chat = Assert.IsType<CleanupChatTurn>(request.Input);
        Assert.Equal("Also old receipts.", chat.Message);
        Assert.Equal(["Archive newsletters."], chat.History!);
    }

    [Fact]
    public async Task AskingCopilotQueuesAChatTurnWithEarlierRequestsAndShowsItsReplyAsGenerated()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateCleanupChatContext(orchestrator);
        var tab = await AskCopilotTwiceAsync(context);
        var reply = CleanupChatReply(orchestrator);

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(reply)));

        // Assert
        var turn = tab.FindAll(".cleanup-turn")[1];
        Assert.Contains("You: Also old receipts.", turn.TextContent);
        Assert.Contains("Generated by Copilot", turn.TextContent);
        Assert.Contains("I proposed archiving 4 receipts.", turn.TextContent);
    }

    [Fact]
    public async Task ACopilotReplySavedAsACardShowsAsAGeneratedCardWithoutActions()
    {
        // Arrange
        // A reply saved as a card shows as that card, still marked as generated and without any way to act.
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateCleanupChatContext(orchestrator);
        var tab = await AskCopilotTwiceAsync(context);
        var reply = CleanupChatReply(orchestrator) with { ResultCardJson = JobCards.Json("Four receipts") };

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(reply)));

        // Assert
        var generated = tab.FindAll(".cleanup-turn")[1].QuerySelector(".cleanup-reply .copilot-output")!;
        Assert.Equal("Four receipts", generated.QuerySelector(".adaptive-card h3")!.TextContent);
        Assert.True(generated.QuerySelector(".adaptive-card .card-actions button")!.HasAttribute("disabled"));
        Assert.Empty(generated.QuerySelectorAll(".generated-summary"));
        Assert.Contains("nothing was changed", generated.QuerySelector(".generated-note")!.TextContent);
    }

    [Fact]
    public async Task AnInvalidCopilotReplyCardFallsBackToTheGeneratedSummary()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateCleanupChatContext(orchestrator);
        var tab = await AskCopilotTwiceAsync(context);
        var reply = CleanupChatReply(orchestrator);
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(reply with { ResultCardJson = JobCards.Json("Four receipts") })));

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(reply with { ResultCardJson = JobCards.Invalid })));

        // Assert
        var turn = tab.FindAll(".cleanup-turn")[1];
        Assert.Empty(turn.QuerySelectorAll(".adaptive-card"));
        Assert.Equal("I proposed archiving 4 receipts.", turn.QuerySelector(".cleanup-reply .copilot-output .generated-summary")!.TextContent);
    }

    [Fact]
    public async Task AFinishedCopilotReplyStaysAfterItsJobLeavesTheJobList()
    {
        // Arrange
        // A finished reply stays after its job leaves the job list; a job that disappears while running isn't "queued".
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateCleanupChatContext(orchestrator);
        var tab = await AskCopilotTwiceAsync(context);
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(CleanupChatReply(orchestrator))));
        var running = Job(orchestrator.Requests[0].Request.Id, MailJobKinds.AgenticCleanupTurn, "gmail-1", WorkItemStatus.Running);
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(running)));

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext()));

        // Assert
        var turns = tab.FindAll(".cleanup-turn");
        Assert.Contains("no longer available", turns[0].TextContent);
        Assert.Contains("I proposed archiving 4 receipts.", turns[1].TextContent);
        Assert.DoesNotContain("Queued for Copilot", tab.Find(".cleanup-chat").TextContent);
    }

    [Fact]
    public async Task ARequestCanBeSavedAsAnInstructionForOneOrAllMailboxes()
    {
        // Arrange
        var cleanup = new FakeCleanup();
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: cleanup);
        var tab = Render(context);
        ShowView(tab, "Cleanup");
        tab.Find("textarea.cleanup-request-input").Input("Never touch receipts.");
        await tab.InvokeAsync(() => tab.Find("button.save-instruction").Click());
        tab.Find("textarea.cleanup-request-input").Input("Archive newsletters after a week.");

        // Act
        await tab.InvokeAsync(() => tab.Find("button.save-instruction-all").Click());

        // Assert
        Assert.Equal(["save gmail-1 Never touch receipts.", "save all Archive newsletters after a week."], cleanup.Calls);
        Assert.Equal(2, tab.FindAll(".cleanup-instructions li").Count);
    }

    [Fact]
    public async Task DeletingAnInstructionWaitsForConfirmation()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: new FakeCleanup());
        var tab = await SaveTwoCleanupInstructionsAsync(context);

        // Act
        await tab.Find("button[aria-label='Delete instruction: Never touch receipts.']").ClickAsync(new());

        // Assert
        Assert.Equal(2, tab.FindAll(".cleanup-instructions li").Count);
    }

    [Fact]
    public async Task ARequestCanBeSavedAsAnInstructionForOneOrAllMailboxesAndDeleted()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: new FakeCleanup());
        var tab = await SaveTwoCleanupInstructionsAsync(context);
        await tab.Find("button[aria-label='Delete instruction: Never touch receipts.']").ClickAsync(new());

        // Act
        await tab.InvokeAsync(() => tab.Find("button.delete-instruction").Click());

        // Assert
        Assert.Single(tab.FindAll(".cleanup-instructions li"));
    }

    [Fact]
    public async Task ACopilotProposedPreviewIsLabelled()
    {
        // Arrange
        var cleanup = new FakeCleanup
        {
            Plan = Plan(PaneCleanupStatus.Prepared,
                new PaneCleanupGroup("g1", "news@example.test", "Weekly digest", "Move to Archive", 3, false, 0, 0, 0, 0,
                    "Proposed by Copilot: Newsletters.")) with { FromCopilot = true }
        };
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: cleanup);
        var tab = Render(context);

        // Act
        ShowView(tab, "Cleanup");

        // Assert
        Assert.Contains("Proposed by Copilot", tab.Find(".cleanup-plan").TextContent);
        Assert.NotNull(tab.Find("button.review-cleanup"));
    }

    [Fact]
    public async Task PrepareCleanupQueuesAPreviewForThatMailbox()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), orchestrator: orchestrator);
        var tab = Render(context);
        ShowView(tab, "Cleanup");

        // Act
        await tab.InvokeAsync(() => tab.Find("button.prepare-cleanup").Click());

        // Assert
        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal((OwnerId, MailJobKinds.BuildCleanupPreview, "gmail-1"), (owner, request.Kind, request.ConnectionAlias));
    }

    [Fact]
    public async Task ARunningPreviewDisablesPrepareCleanup()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)));
        var tab = Render(context);
        ShowView(tab, "Cleanup");

        // Act
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(
            Job("preview", MailJobKinds.BuildCleanupPreview, "gmail-1", WorkItemStatus.Running))));

        // Assert
        Assert.True(tab.Find("button.prepare-cleanup").HasAttribute("disabled"));
    }

    [Fact]
    public async Task APreparedPreviewCountsOnlyItsIncludedGroups()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)),
            cleanup: new FakeCleanup { Plan = ThreeGroupCleanupPlan() });
        var tab = Render(context);

        // Act
        ShowView(tab, "Cleanup");

        // Assert
        Assert.Contains("Preview: 5 messages in 2 groups", tab.Find(".cleanup-plan").TextContent);
        Assert.Contains("Skipped", tab.Find(".cleanup-group[data-excluded=true]").TextContent);
    }

    [Fact]
    public async Task ReviewingAPreviewAsksForConfirmationWithoutQueueingWork()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), orchestrator: orchestrator,
            cleanup: new FakeCleanup { Plan = ThreeGroupCleanupPlan() });
        var tab = Render(context);
        ShowView(tab, "Cleanup");

        // Act
        await tab.InvokeAsync(() => tab.Find("button.review-cleanup").Click());

        // Assert
        Assert.Empty(orchestrator.Requests);
        var confirm = tab.Find(".cleanup-confirm").TextContent;
        Assert.Contains("Move 5 messages in Alice Gmail?", confirm);
        Assert.Contains("Archive (remove Inbox label): 3", confirm);
        Assert.Contains("Move to Trash: 2", confirm);
        Assert.Contains("No email is sent or permanently deleted", confirm);
        Assert.Contains("No unsubscribe request is sent", confirm);
    }

    [Fact]
    public async Task APreviewIsAppliedOnlyAfterTheOwnerConfirmsItsExactDigest()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var plan = ThreeGroupCleanupPlan();
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), orchestrator: orchestrator,
            cleanup: new FakeCleanup { Plan = plan });
        var tab = Render(context);
        ShowView(tab, "Cleanup");
        await tab.InvokeAsync(() => tab.Find("button.review-cleanup").Click());

        // Act
        await tab.InvokeAsync(() => tab.Find("button.confirm-cleanup").Click());

        // Assert
        var (owner, request) = Assert.Single(orchestrator.Requests);
        Assert.Equal(OwnerId, owner);
        Assert.Equal((MailJobKinds.ApplyCleanupPlan, "gmail-1", plan.Id, "digest-1"),
            (request.Kind, request.ConnectionAlias, request.PreviewJobId, request.ConfirmationDigest));
        Assert.Empty(tab.FindAll(".cleanup-confirm"));
    }

    [Fact]
    public async Task AVerifiedUnsubscribeIsOffUntilChosen()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: UnsubscribeCleanup());
        var tab = Render(context);

        // Act
        ShowView(tab, "Cleanup");

        // Assert
        var groups = tab.FindAll(".cleanup-group");
        var choice = groups[0].QuerySelector("label.cleanup-unsubscribe")!;
        Assert.Contains("Also unsubscribe (one-click, verified for promo.example.test)", choice.TextContent);
        Assert.False(choice.QuerySelector("input")!.HasAttribute("checked"));
        Assert.Contains("Unsubscribe isn't available: the sender's signature doesn't cover its unsubscribe request.", groups[1].TextContent);
        Assert.Null(groups[1].QuerySelector("input"));
    }

    [Fact]
    public async Task ChoosingAVerifiedUnsubscribeSavesTheChoice()
    {
        // Arrange
        var cleanup = UnsubscribeCleanup();
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: cleanup);
        var tab = Render(context);
        ShowView(tab, "Cleanup");

        // Act
        await tab.InvokeAsync(() => tab.Find(".cleanup-group label.cleanup-unsubscribe input").Change(true));

        // Assert
        Assert.Equal("unsubscribe gmail-1 g1 True", Assert.Single(cleanup.Calls));
    }

    [Fact]
    public async Task AChosenUnsubscribeIsListedInTheConfirmation()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: UnsubscribeCleanup());
        var tab = Render(context);
        ShowView(tab, "Cleanup");
        await tab.InvokeAsync(() => tab.Find(".cleanup-group label.cleanup-unsubscribe input").Change(true));

        // Act
        await tab.InvokeAsync(() => tab.Find("button.review-cleanup").Click());

        // Assert
        Assert.Contains("Also sends 1 one-click unsubscribe request you approved", tab.Find(".cleanup-confirm").TextContent);
    }

    [Fact]
    public async Task AVerifiedUnsubscribeIsOffUntilChosenAndIsPartOfTheConfirmedDigest()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), orchestrator: orchestrator,
            cleanup: UnsubscribeCleanup());
        var tab = Render(context);
        ShowView(tab, "Cleanup");
        await tab.InvokeAsync(() => tab.Find(".cleanup-group label.cleanup-unsubscribe input").Change(true));
        await tab.InvokeAsync(() => tab.Find("button.review-cleanup").Click());

        // Act
        await tab.InvokeAsync(() => tab.Find("button.confirm-cleanup").Click());

        // Assert
        Assert.Equal("digest-g1-True", Assert.Single(orchestrator.Requests).Request.ConfirmationDigest);
    }

    [Fact]
    public async Task WithdrawingAnUnsubscribeChoiceClosesConfirmationUntilTheSaveFinishes()
    {
        // Arrange
        var pending = new TaskCompletionSource<PaneCleanupPlan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)),
            cleanup: ChosenUnsubscribeCleanup(pending));
        var tab = Render(context);
        ShowView(tab, "Cleanup");
        await tab.InvokeAsync(() => tab.Find("button.review-cleanup").Click());
        var choice = tab.Find(".cleanup-group label.cleanup-unsubscribe input");

        // Act
        var visibleConfirmations = tab.FindAll(".cleanup-confirm").Count;
        _ = tab.InvokeAsync(() => choice.ChangeAsync(new ChangeEventArgs { Value = false }));

        // Assert
        Assert.Equal(1, visibleConfirmations);
        tab.WaitForAssertion(() =>
        {
            Assert.Empty(tab.FindAll(".cleanup-confirm"));
            Assert.True(tab.Find("button.review-cleanup").HasAttribute("disabled"));
            Assert.True(tab.Find(".cleanup-group label.cleanup-unsubscribe input").HasAttribute("disabled"));
        });
    }

    [Fact]
    public async Task AFailedUnsubscribeSaveIsReportedAndReviewCanStartAgain()
    {
        // Arrange
        var pending = new TaskCompletionSource<PaneCleanupPlan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)),
            cleanup: ChosenUnsubscribeCleanup(pending));
        var tab = Render(context);
        ShowView(tab, "Cleanup");
        await tab.InvokeAsync(() => tab.Find("button.review-cleanup").Click());
        var choice = tab.Find(".cleanup-group label.cleanup-unsubscribe input");
        var saving = tab.InvokeAsync(() => choice.ChangeAsync(new ChangeEventArgs { Value = false }));
        tab.WaitForState(() => tab.Find("button.review-cleanup").HasAttribute("disabled"));

        // Act
        pending.SetException(new TimeoutException("simulated save failure"));
        await saving;

        // Assert
        Assert.Empty(tab.FindAll(".cleanup-confirm"));
        Assert.Contains("The change could not be saved", tab.Find("[role=status]").TextContent);
        Assert.False(tab.Find("button.review-cleanup").HasAttribute("disabled"));
    }

    [Fact]
    public async Task ResultsShowTheUnsubscribeOutcomeWithTheSigningDomainOnly()
    {
        // Arrange
        var cleanup = new FakeCleanup
        {
            Plan = Plan(PaneCleanupStatus.Applied,
                new PaneCleanupGroup("g1", "promo@example.test", "Sale", "Move to Trash", 2, false, 2, 0, 0, 0)
                {
                    Unsubscribe = new(OneClickUnsubscribeStatus.Available, "promo.example.test", true, CleanupUnsubscribeOutcome.Succeeded)
                },
                new PaneCleanupGroup("g2", "deals@example.test", "Deals", "Move to Trash", 1, false, 1, 0, 0, 0)
                {
                    Unsubscribe = new(OneClickUnsubscribeStatus.Available, "deals.example.test", false, null)
                })
        };
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: cleanup);
        var tab = Render(context);

        // Act
        ShowView(tab, "Cleanup");

        // Assert
        var results = tab.Find(".cleanup-results").TextContent;
        Assert.Contains("One-click unsubscribe (promo.example.test): succeeded", results);
        Assert.DoesNotContain("deals.example.test", results);
    }

    [Fact]
    public async Task ALeftAloneMessageExplainsWhyItWasLeftAlone()
    {
        // Arrange
        await using var context = CreateContext(PreferenceInbox(), cleanup: PreferenceCleanup());
        var tab = Render(context);

        // Act
        Open(tab, PaneInboxGroup.LeftAlone, "Lunch photos");

        // Assert
        Assert.Contains("Why it's left alone: You chose to always keep", tab.DetailArticle().QuerySelector(".left-alone-reason")!.TextContent);
    }

    [Fact]
    public async Task KeepingASenderFromTheReadingPaneOnlyChangesTaylorOsState()
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var cleanup = PreferenceCleanup();
        var inbox = PreferenceInbox();
        await using var context = CreateContext(inbox, orchestrator: orchestrator, cleanup: cleanup);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.SuggestedCleanup, "Weekly newsletter");

        // Act
        await tab.InvokeAsync(() => PaneButton(tab, "Always keep sender").Click());

        // Assert
        Assert.Equal(["keep gmail-1 b"], cleanup.Calls);
        Assert.Empty(orchestrator.Requests);
        Assert.Empty(inbox.Handled);
    }

    [Fact]
    public async Task CleanupShowsWhatItLearnedAboutSenders()
    {
        // Arrange
        await using var context = CreateContext(PreferenceInbox(), cleanup: PreferenceCleanup());
        var tab = Render(context);

        // Act
        ShowView(tab, "Cleanup");

        // Assert
        Assert.Contains("Learned: kept after you declined cleanup 2 times", tab.Find(".sender-preferences").TextContent);
    }

    [Theory]
    [InlineData(".cleanup-group button", "Skip", "exclude g1 False")]
    [InlineData(".cleanup-group button", "Always keep sender", "exclude g1 True")]
    [InlineData(".sender-preferences button", "Forget", "forget gmail-1 promo@example.test")]
    [InlineData("button.reset-preferences", null, "reset gmail-1")]
    public async Task SkippingAGroupOrKeepingASenderOnlyChangesTaylorOsState(string selector, string? text, string call)
    {
        // Arrange
        var orchestrator = new FakeOrchestrator();
        var cleanup = PreferenceCleanup();
        var inbox = PreferenceInbox();
        await using var context = CreateContext(inbox, orchestrator: orchestrator, cleanup: cleanup);
        var tab = Render(context);
        ShowView(tab, "Cleanup");

        // Act
        await tab.InvokeAsync(() => tab.FindAll(selector).Single(b => text is null || b.TextContent == text).Click());

        // Assert
        Assert.Equal([call], cleanup.Calls);
        Assert.Empty(orchestrator.Requests);
        Assert.Empty(inbox.Handled);
    }

    private static FakeCleanup PreferenceCleanup() => new()
    {
        Plan = Plan(PaneCleanupStatus.Prepared,
            new PaneCleanupGroup("g1", "news@example.test", "Weekly digest", "Move to Archive", 3, false, 0, 0, 0, 0)),
        Preferences = [new PaneSenderPreference("promo@example.test", false, true, 0, 2)]
    };

    private static FakeInbox PreferenceInbox() => new(Overview([(PaneInboxGroup.SuggestedCleanup, [Message("b", "Weekly newsletter", "Suggested: archive")]),
        (PaneInboxGroup.LeftAlone, [Message("c", "Lunch photos", "Kept") with { LeftAloneReason = "You chose to always keep mail from this sender in this mailbox." }])],
        [CleanupGmail]));

    [Fact]
    public async Task EachPreviewGroupShowsWhyItsItemsMatched()
    {
        // Arrange
        var cleanup = new FakeCleanup
        {
            Plan = Plan(PaneCleanupStatus.Prepared,
                new PaneCleanupGroup("g1", "billing@example.test", "Invoice", "Move to Archive", 3, false, 0, 0, 0, 0,
                    "2 share the sender and subject pattern; 1 more is similar in meaning (at least 91% similar)."))
        };
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: cleanup);
        var tab = Render(context);

        // Act
        ShowView(tab, "Cleanup");

        // Assert
        Assert.Equal("Why grouped: 2 share the sender and subject pattern; 1 more is similar in meaning (at least 91% similar).",
            tab.Find(".cleanup-group .match-reason").TextContent);
    }

    [Fact]
    public async Task MoreLikeThisIsHiddenWhenTheIndexIsNotConfigured()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(NewsletterOverview()));
        var tab = Render(context);

        // Act
        Open(tab, PaneInboxGroup.SuggestedCleanup, "Weekly newsletter");

        // Assert
        Assert.Empty(tab.FindAll("button.more-like-this"));
    }

    [Fact]
    public async Task MoreLikeThisListsSimilarMessagesInTheSameMailboxOnlyWhenTheIndexIsConfigured()
    {
        // Arrange
        var inbox = SimilarMessagesInbox();
        await using var context = CreateContext(inbox);
        var tab = Render(context);
        Open(tab, PaneInboxGroup.SuggestedCleanup, "Weekly newsletter");

        // Act
        await tab.InvokeAsync(() => PaneButton(tab, "More like this").Click());

        // Assert
        Assert.Equal((OwnerId, "gmail-1", "b"), Assert.Single(inbox.SimilarLookups));
        var similar = tab.Find(".similar-messages").TextContent;
        Assert.Contains("Monthly roundup", similar);
        Assert.Contains("digest@example.test", similar);
        Assert.Contains("87% similar", similar);
        Assert.Empty(inbox.Handled);
    }

    [Fact]
    public async Task HidingSimilarMessagesClosesTheirList()
    {
        // Arrange
        await using var context = CreateContext(SimilarMessagesInbox());
        var tab = Render(context);
        Open(tab, PaneInboxGroup.SuggestedCleanup, "Weekly newsletter");
        await tab.InvokeAsync(() => PaneButton(tab, "More like this").Click());

        // Act
        await tab.InvokeAsync(() => PaneButton(tab, "Hide similar").Click());

        // Assert
        Assert.Empty(tab.FindAll(".similar-messages"));
    }

    [Fact]
    public async Task AppliedCleanupShowsPartialResultsPerGroup()
    {
        // Arrange
        var cleanup = new FakeCleanup
        {
            Plan = Plan(PaneCleanupStatus.Applied,
                new PaneCleanupGroup("g1", "news@example.test", "Weekly digest", "Move to Archive", 4, false, 2, 1, 0, 1))
        };
        await using var context = CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), cleanup: cleanup);
        var tab = Render(context);

        // Act
        ShowView(tab, "Cleanup");

        // Assert
        var results = tab.Find(".cleanup-results").TextContent;
        Assert.Contains("news@example.test · Weekly digest · From Inbox · Move to Archive", results);
        Assert.Contains("2 moved, 1 skipped, 0 failed, 1 unknown", results);
        Assert.Empty(tab.FindAll("button.review-cleanup"));
    }

    [Fact]
    public async Task TransientInboxFailureIsReportedAsUnavailable()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty, new TimeoutException()));

        // Act
        var tab = Render(context);

        // Assert
        Assert.Contains("Saved Inbox data is temporarily unavailable.", tab.Markup);
        Assert.Contains("could not be refreshed", tab.Markup);
    }

    [Fact]
    public async Task WithoutAnOwnerNothingIsLoaded()
    {
        // Arrange
        var inbox = new FakeInbox(PaneInboxOverview.Empty);
        var selection = new FakeSelection(new("workiq", "Selected workiq."));
        await using var context = CreateContext(inbox, selection, owner: false);

        // Act
        var tab = Render(context, PaneContext() with { OwnerId = null });

        // Assert
        Assert.Contains("Sign in with an owner identity", tab.Markup);
        Assert.Empty(inbox.Queries);
        Assert.Equal(0, selection.Loads);
    }

    [Fact]
    public async Task WithoutAnOwnerAMailboxCannotBeSelected()
    {
        // Arrange
        await using var context = CreateContext(new FakeInbox(PaneInboxOverview.Empty), new FakeSelection(new("workiq", "Selected workiq.")),
            owner: false);
        var tab = Render(context, PaneContext() with { OwnerId = null });

        // Act
        ShowView(tab, "Settings");

        // Assert
        Assert.True(Button(tab, "Use personal").HasAttribute("disabled"));
    }

    [Fact]
    public async Task WatchedFoldersShowTheirHierarchyAndUnreadCountsInTheRail()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();

        // Act
        var tab = fixture.Render();

        // Assert
        var child = tab.RailItem("Receipts");
        Assert.Contains("Archive", tab.Find(".watched-folder-parent").TextContent);
        Assert.Contains("Receipts", tab.Find(".watched-folder-children button").TextContent);
        Assert.Equal("2 unread", child.RailCountLabel());
    }

    [Fact]
    public async Task OpeningAWatchedFolderListsItsMessages()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();
        var tab = fixture.Render();

        // Act
        await tab.RailItem("Receipts").ClickAsync(new());

        // Assert
        Assert.Equal("Receipts", tab.Find("#folder-heading").TextContent);
        Assert.Contains("Receipts · ", tab.Shell().RailSummary);
        Assert.Contains("Shipping confirmation", tab.Find(".message-list").TextContent);
    }

    [Fact]
    public async Task SearchingAWatchedFolderFiltersItsMessages()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();
        var tab = fixture.Render();
        await tab.RailItem("Receipts").ClickAsync(new());

        // Act
        await tab.Find("input[type=search]").InputAsync("invoice");

        // Assert
        Assert.DoesNotContain("Shipping confirmation", tab.Find(".message-list").TextContent);
        Assert.Contains("December invoice", tab.Find(".message-list").TextContent);
    }

    [Fact]
    public async Task OpeningAWatchedFolderMessageShowsItsTextReadOnly()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();
        var tab = await fixture.SearchAsync();

        // Act
        await tab.Find(".message-row").ClickAsync(new());

        // Assert
        Assert.True(tab.Shell().DetailRequest > 0);
        Assert.Equal("<img src=x onerror=alert(1)> Your December invoice is ready.", tab.Find(".folder-message-text").TextContent);
        Assert.Empty(tab.FindAll(".folder-message-text img"));
        Assert.DoesNotContain("Mark handled", tab.Markup);
        Assert.DoesNotContain("Summarize with Copilot", tab.Markup);
    }

    [Fact]
    public async Task AnUnrelatedAccountChangeKeepsTheOpenWatchedFolderMessage()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();
        var tab = await fixture.OpenMessageAsync();

        // Act
        await tab.InvokeAsync(() => fixture.Changes.Publish(OwnerId, ChangeTopic.Account()));

        // Assert
        Assert.NotEmpty(tab.FindAll(".folder-message-text"));
        Assert.Equal(1, fixture.Folders.PathReads);
    }

    [Fact]
    public async Task ANewFolderVersionClosesTheOpenWatchedFolderMessage()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();
        var tab = await fixture.OpenMessageAsync();

        // Act
        await fixture.ChangeVersionAsync(tab);

        // Assert
        tab.WaitForAssertion(() =>
        {
            Assert.Empty(tab.FindAll(".folder-message-text"));
            Assert.Equal(2, fixture.Folders.PathReads);
        });
    }

    [Fact]
    public async Task AWatchedFolderMessageReopensAfterANewFolderVersion()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();
        var tab = await fixture.OpenMessageAsync();
        await fixture.ChangeVersionAsync(tab);
        tab.WaitForState(() => fixture.Folders.PathReads == 2);

        // Act
        await tab.Find(".message-row").ClickAsync(new());

        // Assert
        Assert.NotEmpty(tab.FindAll(".folder-message-text"));
    }

    [Fact]
    public async Task AnEmptiedWatchedFolderUpdatesItsCountListAndOpenMessage()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();
        var tab = await fixture.OpenMessageAsync();
        fixture.Folders.Folders = [fixture.Folders.Folders[0] with { UnreadCount = 0 }];
        fixture.Folders.Messages = [];

        // Act
        await tab.InvokeAsync(() => fixture.Changes.Publish(OwnerId, MailChangeTopics.Folders(fixture.Key.Alias)));

        // Assert
        tab.WaitForAssertion(() =>
        {
            Assert.Equal("0 unread", tab.RailItem("Receipts").RailCountLabel());
            Assert.Contains("No messages match this search.", tab.Markup);
            Assert.Contains("This message is no longer in the saved folder.", tab.Markup);
        });
    }

    [Fact]
    public async Task AnOpenWatchedFolderThatIsNoLongerSyncedSaysSo()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();
        var tab = await fixture.OpenMessageAsync();
        fixture.Folders.Folders = [];

        // Act
        await tab.InvokeAsync(() => fixture.Changes.Publish(OwnerId, MailChangeTopics.Folders(fixture.Key.Alias)));

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("This folder is no longer synced.", tab.Markup));
    }

    [Fact]
    public async Task OpeningAnInboxFolderLeavesAnUnsyncedWatchedFolder()
    {
        // Arrange
        await using var fixture = new WatchedFolderFixture();
        var tab = await fixture.OpenMessageAsync();
        fixture.Folders.Folders = [];
        await tab.InvokeAsync(() => fixture.Changes.Publish(OwnerId, MailChangeTopics.Folders(fixture.Key.Alias)));
        tab.WaitForState(() => tab.Markup.Contains("This folder is no longer synced."));

        // Act
        ShowFolder(tab, PaneInboxGroup.NeedsYou);

        // Assert
        Assert.Equal("Needs you", tab.Find("#folder-heading").TextContent);
    }

    private sealed class WatchedFolderFixture : IAsyncDisposable
    {
        private readonly BunitContext _context;

        public WatchedFolderFixture()
        {
            Folders.Folders = [new(Key, "Receipts", 2, true, default)];
            Folders.Messages =
            [
                new("invoice", "Northwind Studio", "December invoice", Now, false),
                new("shipping", "Contoso Books", "Shipping confirmation", Now.AddDays(-1), false)
            ];
            _context = CreateContext(new FakeInbox(Overview()), changes: Changes, browsing: Folders);
        }

        public FakeOwnerChanges Changes { get; } = new(OwnerId);
        public FakeFolderBrowser Folders { get; } = new();
        public MailFolderKey Key { get; } = new(Gmail.Alias, "receipts");

        public IRenderedComponent<MailTab> Render() => MailTabTests.Render(_context);

        public async Task<IRenderedComponent<MailTab>> SearchAsync()
        {
            var tab = Render();
            await tab.RailItem("Receipts").ClickAsync(new());
            await tab.Find("input[type=search]").InputAsync("invoice");
            return tab;
        }

        public async Task<IRenderedComponent<MailTab>> OpenMessageAsync()
        {
            var tab = await SearchAsync();
            await tab.Find(".message-row").ClickAsync(new());
            return tab;
        }

        public Task ChangeVersionAsync(IRenderedComponent<MailTab> tab)
        {
            Folders.Folders = [Folders.Folders[0] with { Version = new(Guid.NewGuid(), 1, Guid.NewGuid()) }];
            return tab.InvokeAsync(() => Changes.Publish(OwnerId, ChangeTopic.Account(Key.Alias)));
        }

        public ValueTask DisposeAsync() => _context.DisposeAsync();
    }

    private IRenderedComponent<InboxDigestCard> RenderDigest(BunitContext context, List<PaneDestination> selected)
    {
        context.RenderTree.Add<CascadingValue<PaneNavigation>>(p => p.Add(c => c.Value,
            new(new("today"), EventCallback.Factory.Create<PaneDestination>(this, selected.Add))));
        return context.Render<InboxDigestCard>(p => p.Add(c => c.Context, PaneContext()));
    }

    private static async Task<IRenderedComponent<InboxDigestCard>> RenderDigestWithAutomaticTriageAsync(BunitContext context, FakeBriefing inputs)
    {
        var digest = context.Render<InboxDigestCard>(p => p.Add(c => c.Context, PaneContext()));
        await digest.FindAll("button").Single(b => b.TextContent == "Enable automatic triage").ClickAsync(new());
        inputs.Briefing = inputs.Briefing with
        {
            Automatic = true,
            Messages = [.. inputs.Briefing.Messages, .. Enumerable.Range(0, 18).Select(i =>
                inputs.Briefing.Messages[1] with { Id = $"extra-{i}", Subject = $"Extra message {i}" })]
        };
        inputs.Triage = inputs.Triage! with { WaitingForSync = false, LastCompleteAtUtc = Now };
        return digest;
    }

    private static void ShowCompletedTriage(IRenderedComponent<InboxDigestCard> digest, FakeBriefing inputs) =>
        digest.Render(p => p.Add(c => c.Context, PaneContext(
            new WorkItemProgress(inputs.Briefing.JobId.ToString(), "mail", "Automatic Inbox triage", WorkItemStatus.Completed,
                100, "Ready", Now, [], [], MailJobKinds.TriageInbox, "outlook-1"))));

    private static async Task PrepareBriefingCleanupAsync(IRenderedComponent<MailTab> tab)
    {
        ShowView(tab, "Briefing");
        await Button(tab, "Apply all").ClickAsync(new());
    }

    private static void ShowPreparedBriefingReview(IRenderedComponent<MailTab> tab, FakeBriefing inputs) =>
        tab.Render(parameters => parameters.Add(p => p.Context, PaneContext(
            new WorkItemProgress(inputs.Plan.Id.ToString(), "mail", "Review", WorkItemStatus.Completed, 100,
                "Ready", Now, [], [], MailJobKinds.PrepareBriefingCleanup, "outlook-1"))));

    private static MailInboxState CreateInboxState(Queue<TaskCompletionSource<PaneInboxOverview>> pending)
    {
        var inbox = new FakeInbox(PaneInboxOverview.Empty) { Pending = pending };
        var session = new MailPaneSession(new FakeOrchestrator(), inbox, new FakeCleanup(), new FakeFailures(), new FixedTime(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, signedIn: true, lifetime: CancellationToken.None);
        return new MailInboxState(session, _ => Task.CompletedTask);
    }

    private static MailProviderSelection CreateProviderSelection(FakeSelection store, FakeOrchestrator? jobs = null)
    {
        var session = new MailPaneSession(jobs ?? new FakeOrchestrator(), new FakeInbox(PaneInboxOverview.Empty), new FakeCleanup(),
            new FakeFailures(), new FixedTime(), Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, signedIn: true,
            lifetime: CancellationToken.None);
        return new MailProviderSelection(session, store);
    }

    private static FakeCleanup CleanupWithoutMoveAccess() => new()
    {
        Plan = Plan(PaneCleanupStatus.Prepared,
            new PaneCleanupGroup("g1", "news@example.test", "Weekly digest", "Move to Archive", 3, false, 0, 0, 0, 0)),
        Preferences = [new PaneSenderPreference("promo@example.test", true, false, 0, 0)]
    };

    private static BunitContext CreateCleanupChatContext(FakeOrchestrator orchestrator)
    {
        var cleanup = new FakeCleanup();
        cleanup.Instructions.Add(new PaneCleanupInstruction(Guid.NewGuid(), null, "Bank", "Keep mail from my bank."));
        return CreateContext(new FakeInbox(new PaneInboxOverview([CleanupGmail], [], 0)), orchestrator: orchestrator, cleanup: cleanup);
    }

    private static async Task<IRenderedComponent<MailTab>> AskCopilotTwiceAsync(BunitContext context)
    {
        var tab = Render(context);
        ShowView(tab, "Cleanup");
        tab.Find("textarea.cleanup-request-input").Input("Archive newsletters.");
        await tab.InvokeAsync(() => tab.Find("button.send-cleanup-chat").Click());
        tab.Find("textarea.cleanup-request-input").Input("Also old receipts.");
        await tab.InvokeAsync(() => tab.Find("button.send-cleanup-chat").Click());
        return tab;
    }

    private static WorkItemProgress CleanupChatReply(FakeOrchestrator orchestrator) =>
        Job(orchestrator.Requests[1].Request.Id, MailJobKinds.AgenticCleanupTurn, "gmail-1", WorkItemStatus.Completed) with
        {
            Message = "Preview ready. Review and confirm it in Mail before it expires; nothing was changed.",
            Summaries = [new TabSummary("r", "Copilot", "I proposed archiving 4 receipts.", "Generated by Copilot", "mail")]
        };

    private static async Task<IRenderedComponent<MailTab>> SaveTwoCleanupInstructionsAsync(BunitContext context)
    {
        var tab = Render(context);
        ShowView(tab, "Cleanup");
        tab.Find("textarea.cleanup-request-input").Input("Never touch receipts.");
        await tab.InvokeAsync(() => tab.Find("button.save-instruction").Click());
        tab.Find("textarea.cleanup-request-input").Input("Archive newsletters after a week.");
        await tab.InvokeAsync(() => tab.Find("button.save-instruction-all").Click());
        return tab;
    }

    private static PaneCleanupPlan ThreeGroupCleanupPlan() => Plan(PaneCleanupStatus.Prepared,
        new PaneCleanupGroup("g1", "news@example.test", "Weekly digest", "Archive (remove Inbox label)", 3, false, 0, 0, 0, 0),
        new PaneCleanupGroup("g2", "promo@example.test", "Sale", "Move to Trash", 2, false, 0, 0, 0, 0),
        new PaneCleanupGroup("g3", "bank@example.test", "Statement", "Move to Trash", 1, true, 0, 0, 0, 0));

    private static FakeCleanup UnsubscribeCleanup() => new()
    {
        Plan = Plan(PaneCleanupStatus.Prepared,
            new PaneCleanupGroup("g1", "promo@example.test", "Sale", "Move to Trash", 2, false, 0, 0, 0, 0)
            {
                Unsubscribe = new(OneClickUnsubscribeStatus.Available, "promo.example.test", false, null)
            },
            new PaneCleanupGroup("g2", "deals@example.test", "Deals", "Move to Trash", 1, false, 0, 0, 0, 0)
            {
                Unsubscribe = new(OneClickUnsubscribeStatus.HeadersNotSigned, null, false, null)
            })
    };

    private static FakeCleanup ChosenUnsubscribeCleanup(TaskCompletionSource<PaneCleanupPlan?> pending)
    {
        var cleanup = new FakeCleanup
        {
            Plan = Plan(PaneCleanupStatus.Prepared,
                new PaneCleanupGroup("g1", "promo@example.test", "Sale", "Move to Trash", 2, false, 0, 0, 0, 0)
                {
                    Unsubscribe = new(OneClickUnsubscribeStatus.Available, "promo.example.test", true, null)
                })
        };
        cleanup.OnSetUnsubscribe = () => pending.Task;
        return cleanup;
    }

    private static PaneInboxOverview NewsletterOverview() =>
        Overview((PaneInboxGroup.SuggestedCleanup, [Message("b", "Weekly newsletter", "Archive")]));

    private static FakeInbox SimilarMessagesInbox() => new(NewsletterOverview())
    {
        Similar = [new PaneSimilarMessage("c", "digest@example.test", "Monthly roundup", Now.AddDays(-1), 0.876)]
    };

    private static BunitContext CreateContext(FakeInbox inbox, FakeSelection? selection = null,
        FakeOrchestrator? orchestrator = null, bool owner = true, FakeCleanup? cleanup = null, FakeOwnerChanges? changes = null,
        FakeFolderBrowser? browsing = null)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<IOwnerChanges>(changes ?? new FakeOwnerChanges(OwnerId));
        context.AddCurrentUser();
        context.Services.AddSingleton<IMailPaneInbox>(inbox);
        context.Services.AddSingleton<IMailFolderBrowsing>(browsing ?? new FakeFolderBrowser());
        context.Services.AddSingleton<IMailPaneCleanup>(cleanup ?? new FakeCleanup());
        context.Services.AddSingleton<IMailboxSelection>(selection ?? new FakeSelection(new("workiq", "Selected workiq.")));
        context.Services.AddSingleton<IAgentOrchestratorService>(orchestrator ?? new FakeOrchestrator());
        context.Services.AddSingleton<IPaneFailures, FakeFailures>();
        context.Services.AddSingleton<TimeProvider>(new FixedTime());
        context.Services.AddLogging();
        var auth = context.AddAuthorization().SetAuthorized("alice");
        if (owner)
        {
            auth.SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        }
        return context;
    }

    private static IRenderedComponent<MailTab> Render(BunitContext context, PaneViewContext? paneContext = null) =>
        context.Render<MailTab>(parameters => parameters.Add(p => p.Title, "Mail").Add(p => p.Context, paneContext ?? PaneContext()));

    private static PaneViewContext PaneContext(params WorkItemProgress[] items) => new(items, null, default, default, OwnerId: OwnerId);

    private static string Group(IRenderedComponent<MailTab> tab, PaneInboxGroup group)
    {
        ShowFolder(tab, group);
        return tab.Find($".message-list[data-group={group}]").TextContent;
    }

    private static void ShowFolder(IRenderedComponent<MailTab> tab, PaneInboxGroup group)
    {
        ShowTab(tab, "Analysis");
        RailItem(tab, MailInboxState.FolderTitle(group)).Click();
    }

    private static void ShowView(IRenderedComponent<MailTab> tab, string view)
    {
        if (view is "Briefing" or "Cleanup")
        {
            ShowTab(tab, "Analysis");
        }
        RailItem(tab, view).Click();
    }

    // Switches Mail's Inbox and Analysis tabs, leaving the current one alone.
    private static void ShowTab(IRenderedComponent<MailTab> tab, string name)
    {
        var button = SectionTab(tab, name);
        if (button.GetAttribute("aria-current") != "page")
        {
            button.Click();
        }
    }

    private static AngleSharp.Dom.IElement SectionTab(IRenderedComponent<MailTab> tab, string name) =>
        tab.FindAll("nav.mail-section-tabs button").Single(button => button.TextContent.Trim() == name);

    private static AngleSharp.Dom.IElement RailItem(IRenderedComponent<MailTab> tab, string text) =>
        tab.RailItem(text);

    private static void Open(IRenderedComponent<MailTab> tab, PaneInboxGroup group, string subject)
    {
        ShowFolder(tab, group);
        tab.FindAll(".message-row").Single(row => row.QuerySelector(".row-subject")!.TextContent == subject).Click();
    }

    private static AngleSharp.Dom.IElement PaneButton(IRenderedComponent<MailTab> tab, string text) =>
        tab.FindAll("article[aria-label] > [role=toolbar] button").Single(button => button.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<MailTab> tab, string text) =>
        tab.FindAll("button").Single(button => button.TextContent.Trim() == text || button.GetAttribute("aria-label") == text);


    private static PaneInboxMessage Message(string id, string subject, string status) =>
        new(Gmail.Alias, id, "sender@example.test", subject, Now.AddHours(-1), false, null, null, status);

    private static PaneInboxOverview Overview(params (PaneInboxGroup Group, PaneInboxMessage[] Messages)[] groups) =>
        Overview(groups, [Gmail]);

    private static PaneInboxOverview Overview((PaneInboxGroup Group, PaneInboxMessage[] Messages)[] groups, PaneInboxMailbox[] mailboxes) =>
        new(mailboxes, groups.Select(g => new PaneInboxPage(g.Group, g.Messages.Length, g.Messages)).ToArray(),
            groups.Where(g => g.Group == PaneInboxGroup.NeedsYou).Sum(g => g.Messages.Length))
        {
            Inbox = new(groups.Sum(g => g.Messages.Length),
                groups.SelectMany(g => g.Messages).OrderByDescending(m => m.ReceivedAtUtc).ToArray())
        };

    private static PaneCleanupPlan Plan(PaneCleanupStatus status, params PaneCleanupGroup[] groups) =>
        new(Guid.NewGuid(), Gmail.Alias, status, Now.AddMinutes(10), "digest-1", 0, groups);

    private static WorkItemProgress Job(string id, JobKind kind, string alias, WorkItemStatus status) =>
        new(id, "mail", kind.ToString(), status, 0, status.ToString(), Now, [], [], kind, alias);

    private sealed class FakeFolderBrowser : IMailFolderBrowsing
    {
        public IReadOnlyList<SavedMailFolder> Folders { get; set; } = [];
        public IReadOnlyList<SavedFolderMessage> Messages { get; set; } = [];
        public int PathReads { get; private set; }

        public Task<IReadOnlyList<SavedMailFolder>> ListAsync(CancellationToken ct) => Task.FromResult(Folders);

        public Task<IReadOnlyList<MailFolderPathItem>?> GetPathAsync(MailFolderKey folder, CancellationToken ct)
        {
            PathReads++;
            return Task.FromResult<IReadOnlyList<MailFolderPathItem>?>([new("archive", "Archive"), new(folder.FolderId, "Receipts")]);
        }

        public Task<SavedFolderPage> SearchAsync(MailFolderKey folder, string search, int offset, int count, CancellationToken ct)
        {
            var matches = Messages.Where(m => m.Subject.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
            return Task.FromResult(new SavedFolderPage(matches.Skip(offset).Take(count).ToArray(), matches.Length));
        }

        public Task<SavedFolderReading?> ReadPreviewAsync(MailFolderKey folder, string messageId, CancellationToken ct) =>
            Task.FromResult(Messages.FirstOrDefault(m => m.Id == messageId) is { } message ? new SavedFolderReading(message, "Preview", true) : null);

        public Task<SavedFolderReading?> ReadAsync(MailFolderKey folder, string messageId, CancellationToken ct) =>
            Task.FromResult(Messages.FirstOrDefault(m => m.Id == messageId) is { } message
                ? new SavedFolderReading(message, "<img src=x onerror=alert(1)> Your December invoice is ready.", false) : null);
    }

    /// <summary>Plays the dashboard shell: each navigation becomes the pane's current destination.</summary>
    private sealed class NavigationHarness(BunitContext context, PaneDestination start)
    {
        private IRenderedComponent<CascadingValue<PaneNavigation>>? _root;

        public PaneDestination Current { get; private set; } = start;

        public IRenderedComponent<MailTab> Render()
        {
            _root = context.Render<CascadingValue<PaneNavigation>>(Parameters);
            return _root.FindComponent<MailTab>();
        }

        public void Go(PaneDestination destination)
        {
            Current = destination;
            _root!.Render(Parameters);
        }

        private void Parameters(ComponentParameterCollectionBuilder<CascadingValue<PaneNavigation>> parameters) =>
            parameters.Add(c => c.Value, new PaneNavigation(Current, EventCallback.Factory.Create<PaneDestination>(this, Go)))
                .AddChildContent<MailTab>(child => child.Add(p => p.Title, "Mail").Add(p => p.Context, PaneContext()));
    }

    private sealed class FakeInbox(PaneInboxOverview overview, Exception? failure = null) : IMailPaneInbox
    {
        public Dictionary<(string Alias, string MessageId), PaneInboxSelection> Messages { get; } = [];
        public Func<(string Alias, string MessageId), PaneInboxSelection?>? Lookup { get; init; }
        public List<(string Alias, string MessageId)> Lookups { get; } = [];

        public Task<PaneInboxSelection?> GetMessageAsync(string alias, string messageId, CancellationToken ct)
        {
            Lookups.Add((alias, messageId));
            return Task.FromResult(Lookup is { } lookup ? lookup((alias, messageId)) : Messages.GetValueOrDefault((alias, messageId)));
        }

        public int PageSize => 25;
        public Func<PaneInboxQuery, PaneInboxOverview>? Respond { get; init; }
        public Queue<TaskCompletionSource<PaneInboxOverview>>? Pending { get; init; }
        public List<(Guid OwnerId, PaneInboxQuery Query)> Queries { get; } = [];
        public List<(Guid, string, string, bool)> Handled { get; } = [];
        public Func<CancellationToken, Task<bool>>? OnHandled { get; set; }
        public IReadOnlyList<PaneSimilarMessage>? Similar { get; init; }
        public List<(Guid, string, string)> SimilarLookups { get; } = [];

        public bool SimilarityEnabled => Similar is not null;

        public Task<IReadOnlyList<PaneSimilarMessage>> FindSimilarAsync(string alias, string messageId, CancellationToken ct)
        {
            SimilarLookups.Add((OwnerId, alias, messageId));
            return Task.FromResult(Similar ?? []);
        }

        public Task<PaneInboxOverview> GetOverviewAsync(PaneInboxQuery query, CancellationToken ct)
        {
            Queries.Add((OwnerId, query with { Limits = new Dictionary<PaneInboxGroup, int>(query.Limits) }));
            if (Pending is { Count: > 0 })
            {
                return Pending.Dequeue().Task;
            }
            return failure is null ? Task.FromResult(Respond?.Invoke(query) ?? overview) : Task.FromException<PaneInboxOverview>(failure);
        }

        public Task<bool> SetHandledAsync(string alias, string messageId, bool handled, CancellationToken ct)
        {
            Handled.Add((OwnerId, alias, messageId, handled));
            return OnHandled?.Invoke(ct) ?? Task.FromResult(true);
        }
    }

    private sealed class FakeCleanup : IMailPaneCleanup
    {
        public PaneCleanupPlan? Plan { get; set; }
        public IReadOnlyList<PaneSenderPreference> Preferences { get; set; } = [];
        public List<string> Calls { get; } = [];
        public Func<Task<PaneCleanupPlan?>>? OnSetUnsubscribe { get; set; }

        public Task<PaneCleanupPlan?> GetLatestPlanAsync(string alias, CancellationToken ct) =>
            Task.FromResult(alias == Plan?.MailboxAlias ? Plan : null);

        public Task<PaneCleanupPlan?> ExcludeGroupAsync(Guid planId, string groupKey, bool keepSender, CancellationToken ct)
        {
            Calls.Add($"exclude {groupKey} {keepSender}");
            return Task.FromResult(Plan);
        }

        public Task<PaneCleanupPlan?> SetUnsubscribeSelectedAsync(string alias, Guid planId, string groupKey, bool selected,
            CancellationToken ct)
        {
            Calls.Add($"unsubscribe {alias} {groupKey} {selected}");
            if (OnSetUnsubscribe is { } onSetUnsubscribe)
            {
                return onSetUnsubscribe();
            }
            Plan = Plan! with
            {
                Digest = $"digest-{groupKey}-{selected}",
                Groups = Plan.Groups.Select(g => g.Key == groupKey ? g with { Unsubscribe = g.Unsubscribe! with { Selected = selected } } : g)
                    .ToArray()
            };
            return Task.FromResult<PaneCleanupPlan?>(Plan);
        }

        public Task<bool> KeepSenderAsync(string alias, string messageId, CancellationToken ct)
        {
            Calls.Add($"keep {alias} {messageId}");
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<PaneSenderPreference>> ListPreferencesAsync(string alias, CancellationToken ct) =>
            Task.FromResult(Preferences);

        public Task<bool> ForgetSenderAsync(string alias, string sender, CancellationToken ct)
        {
            Calls.Add($"forget {alias} {sender}");
            return Task.FromResult(true);
        }

        public Task<int> ResetPreferencesAsync(string alias, CancellationToken ct)
        {
            Calls.Add($"reset {alias}");
            return Task.FromResult(1);
        }

        public List<PaneCleanupInstruction> Instructions { get; } = [];

        public Task<IReadOnlyList<PaneCleanupInstruction>> ListInstructionsAsync(string alias, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PaneCleanupInstruction>>([.. Instructions.Where(i => i.MailboxAlias is null || i.MailboxAlias == alias)]);

        public Task<PaneCleanupInstructionResult> SaveInstructionAsync(string? alias, string name, string text, CancellationToken ct)
        {
            Calls.Add($"save {alias ?? "all"} {text}");
            Instructions.Add(new PaneCleanupInstruction(Guid.NewGuid(), alias, name, text));
            return Task.FromResult(PaneCleanupInstructionResult.Saved);
        }

        public Task<bool> DeleteInstructionAsync(Guid id, CancellationToken ct)
        {
            Calls.Add("delete instruction");
            return Task.FromResult(Instructions.RemoveAll(i => i.Id == id) == 1);
        }
    }

    private sealed class FakeSelection(MailboxSelection? initial) : IMailboxSelection
    {
        public int Loads { get; private set; }
        public List<(Guid, string, DateTimeOffset)> Selected { get; } = [];
        public Task<MailboxSelection?>? PendingLoad { get; init; }
        public Task<MailboxSelection>? Pending { get; init; }

        public Task<MailboxSelection?> LoadAsync(CancellationToken ct)
        {
            Loads++;
            return PendingLoad ?? Task.FromResult(initial);
        }

        public Task<MailboxSelection> SelectAsync(string alias, DateTimeOffset selectedAtUtc, CancellationToken ct)
        {
            Selected.Add((OwnerId, alias, selectedAtUtc));
            return Pending ?? Task.FromResult(new MailboxSelection(alias, $"Selected {alias}."));
        }
    }

    private sealed class FakeOrchestrator : IAgentOrchestratorService
    {
        public List<(Guid OwnerId, TabWorkRequest Request)> Requests { get; } = [];
        public Guid? PreviewId { get; init; }
        public Exception? QueueFailure { get; init; }
        public Func<TabWorkRequest, Task<WorkItemProgress>>? QueueResult { get; set; }

        public Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add((OwnerId, request));
            if (QueueResult is { } queue)
                return queue(request);
            if (QueueFailure is { } failure)
            {
                return Task.FromException<WorkItemProgress>(failure);
            }
            var id = request.Kind == MailJobKinds.PrepareBriefingCleanup && PreviewId is { } preview ? preview.ToString() : request.Id;
            return Task.FromResult(new WorkItemProgress(id, request.Source, request.Title, WorkItemStatus.Queued, 0,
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

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsSavedDataUnavailable(Exception exception) => false;
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
