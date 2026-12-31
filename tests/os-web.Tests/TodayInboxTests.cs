using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Today;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class TodayInboxTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task TodayShowsOnlyTheOwnersSavedNeedsYouAndSourceStatus()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (gmail, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice-gmail");
        var (outlook, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        var (other, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob-gmail");
        await test.SeedAsync(test.OwnerId, gmail, InboxDatabaseTest.Message("shared", "Gmail needs a reply"),
            InboxDatabaseTest.Message("unclassified", "Unclassified mail"));
        await test.SeedAsync(test.OwnerId, outlook, InboxDatabaseTest.Message("shared", "Outlook needs action"));
        await test.SeedAsync(test.OtherOwnerId, other, InboxDatabaseTest.Message("shared", "Other owner's mail"));
        await test.ClassifyAsync(test.OwnerId, gmail, ("shared", MailCategory.Reply, MailSuggestion.Keep));
        await test.ClassifyAsync(test.OwnerId, outlook, ("shared", MailCategory.TakeAction, MailSuggestion.Keep));
        await test.ClassifyAsync(test.OtherOwnerId, other, ("shared", MailCategory.Reply, MailSuggestion.Keep));
        var savedToday = await test.Inbox.GetTodayAsync(default);
        var outlookMessages = savedToday.NeedsYou.Messages.Where(message => message.MailboxAlias == outlook).ToArray();
        var outlookMessage = outlookMessages.First();
        var queue = test.Alice.JobQueue;
        var grant = await test.Alice.AccountConnections().GetGrantAsync(outlook, default);
        await queue.EnqueueAsync(new("briefing", "mail", "Refresh briefing", Kind: MailJobKinds.DigestInboxBriefing,
            ConnectionAlias: outlook), replaySafe: true, default);
        var digestJob = await test.System.GetRequiredService<IJobClaimStore>().ClaimAsync(default)
            ?? throw new InvalidOperationException("The synthetic briefing job was not claimable.");
        var briefing = new InboxBriefing(digestJob.Id, Guid.NewGuid(), grant!.Revision, outlookMessage.ReceivedAtUtc,
            [new("shared", outlookMessage.ContentVersion, outlookMessage.Sender, outlookMessage.Subject, BriefingSection.NeedsYou,
                BriefingSection.NeedsYou, "A deadline is approaching.", "You need to approve the change.", [], false)], [], 0);
        var finished = await test.System.GetRequiredService<IJobLeaseStore>().FinishAsync(digestJob, WorkItemStatus.Completed, "Done.", null,
            new JobResult([], [], 1, 0).WithSection("mail.inboxBriefing", briefing), TimeSpan.Zero, default);
        test.Provider.SetFailure(test.Mailbox(test.OwnerId, gmail), AccountProviderFailure.Transient);
        var syncFailure = await Record.ExceptionAsync(() => test.SyncAsync(test.OwnerId, gmail));
        test.Provider.SetFailure(test.Mailbox(test.OwnerId, gmail), null);
        test.Provider.InboxReads.Clear();
        await test.Bob.Jobs.QueueAsync(new TabWorkRequest("bob-refresh", "mail", "Private job",
            Kind: MailJobKinds.SyncInbox, ConnectionAlias: other));

        await using var ui = new BunitContext();
        var paneViews = await ConfigureTodayAsync(ui, test, outlook);
        var paneContext = new PaneViewContext([], null, default, default, default, OwnerId: test.OwnerId);

        // Act
        var tab = RenderToday(ui, paneViews, paneContext);
        tab.WaitForState(() => tab.Markup.Contains("Inbox digest", StringComparison.Ordinal)
            && tab.Markup.Contains("Gmail needs a reply", StringComparison.Ordinal)
            && tab.Markup.Contains("Outlook needs action", StringComparison.Ordinal)
            && tab.Markup.Contains("An Inbox couldn't be refreshed. See Sources for details.", StringComparison.Ordinal));
        var initialMarkup = tab.Markup;
        var outlookRows = MessageRows(tab, "Outlook needs action").Select(row => row.TextContent).ToArray();
        var gmailRows = MessageRows(tab, "Gmail needs a reply").Select(row => row.TextContent).ToArray();
        await tab.InvokeAsync(() => tab.Find(".today-sources-toggle").ClickAsync(new MouseEventArgs()));
        var sourcesMarkup = tab.Markup;
        var calendarRefreshButtons = tab.FindAll("button").Where(button =>
            button.GetAttribute("aria-label")?.StartsWith("Refresh calendars for ", StringComparison.Ordinal) == true).ToArray();

        // Assert
        Assert.All(savedToday.NeedsYou.Messages, message => Assert.Equal("Reason.", message.Rationale));
        Assert.Single(outlookMessages);
        Assert.IsType<JobSnapshot>(digestJob);
        Assert.True(finished);
        Assert.IsAssignableFrom<JobFailureException>(syncFailure);
        Assert.Contains("Inbox digest", initialMarkup);
        Assert.Contains("Gmail needs a reply", initialMarkup);
        Assert.Contains("Outlook needs action", initialMarkup);
        Assert.Contains("An Inbox couldn't be refreshed. See Sources for details.", initialMarkup);
        var outlookRow = Assert.Single(outlookRows);
        Assert.Contains("You need to approve the change.", outlookRow);
        Assert.Contains("A deadline is approaching.", outlookRow);
        var gmailRow = Assert.Single(gmailRows);
        Assert.Contains("Reason.", gmailRow);
        Assert.DoesNotContain("You need to approve the change.", gmailRow);
        Assert.DoesNotContain("Unclassified mail", initialMarkup);
        Assert.DoesNotContain("Other owner's mail", initialMarkup);
        Assert.DoesNotContain("bob-gmail", initialMarkup);
        Assert.DoesNotContain("Private job", initialMarkup);
        Assert.Contains("Last successful Inbox refresh:", sourcesMarkup);
        Assert.Contains("Showing the last successful sync.", sourcesMarkup);
        Assert.DoesNotContain("bob-gmail", sourcesMarkup);
        Assert.Single(calendarRefreshButtons);
        Assert.Empty(test.Provider.InboxReads);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresTheory]
    [InlineData("refresh")]
    [InlineData("handle")]
    public async Task TodayInboxActionsApplyOnlyToTheSelectedMailbox(string action)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var (gmail, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice-gmail");
        var (outlook, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Graph, "alice-outlook");
        var (other, _) = await test.ConnectAsync(test.OtherOwnerId, ConnectedAccountProviders.Google, "bob-gmail");
        await test.SeedAsync(test.OwnerId, gmail, InboxDatabaseTest.Message("shared", "Gmail needs a reply"));
        await test.SeedAsync(test.OwnerId, outlook, InboxDatabaseTest.Message("shared", "Outlook needs action"));
        await test.SeedAsync(test.OtherOwnerId, other, InboxDatabaseTest.Message("shared", "Other owner's mail"));
        await test.ClassifyAsync(test.OwnerId, gmail, ("shared", MailCategory.Reply, MailSuggestion.Keep));
        await test.ClassifyAsync(test.OwnerId, outlook, ("shared", MailCategory.TakeAction, MailSuggestion.Keep));
        await test.ClassifyAsync(test.OtherOwnerId, other, ("shared", MailCategory.Reply, MailSuggestion.Keep));
        test.Provider.InboxReads.Clear();
        await using var ui = new BunitContext();
        var paneViews = await ConfigureTodayAsync(ui, test, outlook);
        var refreshCount = 0;
        var paneContext = new PaneViewContext([], null, default, default,
            EventCallback.Factory.Create(ui, () => { refreshCount++; }), OwnerId: test.OwnerId);
        var tab = RenderToday(ui, paneViews, paneContext);
        tab.WaitForState(() => tab.Markup.Contains("Gmail needs a reply", StringComparison.Ordinal)
            && tab.Markup.Contains("Outlook needs action", StringComparison.Ordinal));
        var refreshInbox = action == "refresh";
        const string gmailRefresh = "#today-sources .pane-refresh[aria-label^='Refresh Inbox for '][aria-label*='alice-gmail']";
        if (refreshInbox)
        {
            await tab.InvokeAsync(() => tab.Find(".today-sources-toggle").ClickAsync(new MouseEventArgs()));
            tab.WaitForElement(gmailRefresh);
        }
        Func<IEnumerable<AngleSharp.Dom.IElement>> findTargets = refreshInbox
            ? () => tab.FindAll(gmailRefresh)
            : () => MessageRows(tab, "Gmail needs a reply").Select(message =>
                message.QuerySelector(".today-row-actions button") ?? throw new InvalidOperationException("No action button on the message."));

        // Act
        var targets = await tab.InvokeAsync(async () =>
        {
            var buttons = findTargets().ToArray();
            await buttons.First().ClickAsync(new MouseEventArgs());
            return buttons;
        });
        var jobs = await test.Orchestrator.GetAllAsync();
        var jobsLabel = refreshInbox ? ReadPendingJobLabel(tab, paneViews, paneContext with { WorkItems = jobs }) : null;
        var handledMarkup = tab.Markup;
        var inbox = await test.Inbox.GetOverviewAsync(new InboxQuery(Mailbox: gmail), default);
        var bobsToday = await test.Bob.Mail.Inbox.GetTodayAsync(default);

        // Assert
        Assert.Single(targets);
        if (refreshInbox)
        {
            Assert.Equal(1, refreshCount);
            var refresh = Assert.Single(jobs, job => job.Kind == MailJobKinds.SyncInbox && job.Status == WorkItemStatus.Queued);
            Assert.Equal((MailJobKinds.SyncInbox, gmail, WorkItemStatus.Queued), (refresh.Kind, refresh.ConnectionAlias, refresh.Status));
            Assert.Equal("Running · 1", jobsLabel);
        }
        else
        {
            Assert.DoesNotContain("Gmail needs a reply", handledMarkup);
            Assert.Contains("Outlook needs action", handledMarkup);
            var handled = Assert.Single(inbox.Messages, message => message.MessageId == "shared");
            Assert.NotNull(handled.HandledAtUtc);
            Assert.False(handled.IsRead);
        }
        Assert.Single(bobsToday.NeedsYou.Messages);
        Assert.Empty(test.Provider.InboxReads);
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    private static async Task<PaneViewManager> ConfigureTodayAsync(BunitContext ui, InboxDatabaseTest test, string calendarAlias)
    {
        ui.AddDashboardShell();
        ui.Services.AddSingleton(test.Inbox);
        ui.Services.AddSingleton(test.Alice.Mail.Content);
        ui.Services.AddSingleton(TestAccountProviders.Settings());
        var opened = test.Alice;
        var user = ui.CascadeUser(test.OwnerId, opened.Changes);
        user.Features.Set(opened.Mail);
        user.Features.Set(test.Orchestrator);
        var agenda = Substitute.For<ICalendarAgenda>();
        agenda.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] { new CalendarAccount(calendarAlias, "alice-outlook", null, [], null) });
        user.Features.Set(agenda);
        ui.Services.AddSingleton(agenda);
        ui.Services.AddHybridCache();
        ui.Services.AddLogging();
        ui.Services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        ui.Services.AddSingleton<ISharedCache, SharedCache>();
        ui.Services.AddSingleton(test.Orchestrator);
        ui.Services.AddSingleton(TimeProvider.System);
        ui.Services.AddSingleton<ILogger<TodayTab>>(NullLogger<TodayTab>.Instance);
        ui.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        ui.Services.AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(MailJobKinds.SyncInbox);
        ui.Services.AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(CalendarJobKinds.SyncCalendar);
        ui.Services.AddPaneViews();
        ui.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, test.OwnerId.ToString()));
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/today.js").Setup<string>("getTimeZone").SetResult("UTC");
        await new CalendarPaneInputs.Link().BindAsync(user, ui.Services);
        await new MailPaneInputs.Link().BindAsync(user, ui.Services);
        await new TodayPaneInputs.Link().BindAsync(user, ui.Services);
        return ui.Services.GetRequiredService<PaneViewManager>();
    }

    private static IRenderedComponent<DashboardShell> RenderToday(BunitContext ui, PaneViewManager paneViews, PaneViewContext context) =>
        ui.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, paneViews.Compose(context))
            .Add(component => component.WorkItems, context.WorkItems));

    private static string ReadPendingJobLabel(IRenderedComponent<DashboardShell> tab, PaneViewManager paneViews, PaneViewContext context)
    {
        tab.Render(parameters => parameters
            .Add(component => component.Tabs, paneViews.Compose(context))
            .Add(component => component.WorkItems, context.WorkItems));
        return tab.WaitForElement(".today-jobs-pill").TextContent.Trim();
    }

    private static IEnumerable<AngleSharp.Dom.IElement> MessageRows(IRenderedComponent<DashboardShell> tab, string subject) =>
        tab.FindAll(".today-message").Where(row => row.TextContent.Contains(subject, StringComparison.Ordinal));
}
