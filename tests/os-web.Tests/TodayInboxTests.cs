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
    public async Task TodayShowsOwnedNeedsYouAndJobsAndHandlesMailLocally()
    {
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
        Assert.All(savedToday.NeedsYou.Messages, message => Assert.Equal("Reason.", message.Rationale));
        var outlookMessage = Assert.Single(savedToday.NeedsYou.Messages, message => message.MailboxAlias == outlook);
        var queue = test.Alice.GetRequiredService<ITayOsUser>().JobQueue;
        var grant = await test.Alice.GetRequiredService<AccountConnections>().GetGrantAsync(outlook, default);
        await queue.EnqueueAsync(new("briefing", "mail", "Refresh briefing", Kind: MailJobKinds.DigestInboxBriefing,
            ConnectionAlias: outlook), replaySafe: true, default);
        var digestJob = await test.ClaimAsync();
        var briefing = new InboxBriefing(digestJob.Id, Guid.NewGuid(), grant!.Revision, outlookMessage.ReceivedAtUtc,
            [new("shared", outlookMessage.ContentVersion, outlookMessage.Sender, outlookMessage.Subject, BriefingSection.NeedsYou,
                BriefingSection.NeedsYou, "A deadline is approaching.", "You need to approve the change.", [], false)], [], 0);
        Assert.True(await test.System.GetRequiredService<IJobLeaseStore>().FinishAsync(digestJob, WorkItemStatus.Completed, "Done.", null,
            new JobResult([], [], 1, 0).WithSection("InboxBriefing", briefing), TimeSpan.Zero, default));
        test.Provider.SetFailure(test.Mailbox(test.OwnerId, gmail), AccountProviderFailure.Transient);
        await Assert.ThrowsAnyAsync<JobFailureException>(() => test.SyncAsync(test.OwnerId, gmail));
        test.Provider.SetFailure(test.Mailbox(test.OwnerId, gmail), null);
        test.Provider.InboxReads.Clear();
        await test.Bob.GetRequiredService<ITayOsUser>().Jobs.QueueAsync(new TabWorkRequest("bob-refresh", "mail", "Private job",
            Kind: MailJobKinds.SyncInbox, ConnectionAlias: other));

        await using var ui = new BunitContext();
        ui.AddDashboardShell();
        ui.Services.AddSingleton(test.Inbox);
        ui.Services.AddSingleton(test.Alice.GetRequiredService<ITayOsUser>().Mail.Content);
        ui.Services.AddSingleton(test.Alice.GetRequiredService<IOwnerChanges>());
        ui.Services.AddSingleton(TestAccountProviders.Settings());
        var opened = test.Alice.GetRequiredService<ITayOsUser>();
        var user = ui.CascadeUser(test.OwnerId, opened.Changes);
        user.Features.Set(opened.Mail);
        user.Features.Set(test.Orchestrator);
        var agenda = Substitute.For<ICalendarAgenda>();
        agenda.ReadAsync(Arg.Any<CancellationToken>()).Returns(new[] { new CalendarAccount(outlook, "alice-outlook", null, [], null) });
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
        // The registered modules' jobs enable their panes, as AddMail() and AddCalendar() do.
        ui.Services.AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(MailJobKinds.SyncInbox);
        ui.Services.AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(CalendarJobKinds.SyncCalendar);
        ui.Services.AddPaneViews();
        ui.AddAuthorization().SetAuthorized("alice").SetClaims(new Claim(OwnerIdentity.ClaimType, test.OwnerId.ToString()));
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/today.js").Setup<string>("getTimeZone").SetResult("UTC");
        await new CalendarPaneInputs.Link().BindAsync(user, ui.Services);
        await new MailPaneInputs.Link().BindAsync(user, ui.Services);
        await new TodayPaneInputs.Link().BindAsync(user, ui.Services);

        var refreshCount = 0;
        var paneContext = new PaneViewContext([], null, default, default,
            EventCallback.Factory.Create(ui, () => { refreshCount++; }), OwnerId: test.OwnerId);
        var paneViews = ui.Services.GetRequiredService<PaneViewManager>();
        var tab = ui.Render<DashboardShell>(parameters => parameters
            .Add(component => component.Tabs, paneViews.Compose(paneContext))
            .Add(component => component.WorkItems, paneContext.WorkItems));
        tab.WaitForAssertion(() =>
        {
            Assert.Contains("Inbox digest", tab.Markup);
            Assert.Contains("Gmail needs a reply", tab.Markup);
            Assert.Contains("Outlook needs action", tab.Markup);
            Assert.Contains("An Inbox couldn't be refreshed. See Sources for details.", tab.Markup);
        });
        var outlookRow = Assert.Single(tab.FindAll(".today-message"), row => row.TextContent.Contains("Outlook needs action", StringComparison.Ordinal));
        Assert.Contains("You need to approve the change.", outlookRow.TextContent);
        Assert.Contains("A deadline is approaching.", outlookRow.TextContent);
        var gmailRow = Assert.Single(tab.FindAll(".today-message"), row => row.TextContent.Contains("Gmail needs a reply", StringComparison.Ordinal));
        Assert.Contains("Reason.", gmailRow.TextContent);
        Assert.DoesNotContain("You need to approve the change.", gmailRow.TextContent);
        Assert.DoesNotContain("Unclassified mail", tab.Markup);
        Assert.DoesNotContain("Other owner's mail", tab.Markup);
        Assert.DoesNotContain("bob-gmail", tab.Markup);
        Assert.DoesNotContain("Private job", tab.Markup);
        await tab.Find(".today-sources-toggle").ClickAsync(new MouseEventArgs());
        Assert.Contains("Last successful Inbox refresh:", tab.Markup);
        Assert.Contains("Showing the last successful sync.", tab.Markup);
        Assert.DoesNotContain("bob-gmail", tab.Markup);
        Assert.Single(tab.FindAll("button"), button => button.GetAttribute("aria-label")?.StartsWith("Refresh calendars for ", StringComparison.Ordinal) == true);

        var gmailRefresh = Assert.Single(tab.FindAll("#today-sources .pane-refresh"), button =>
            button.GetAttribute("aria-label") is { } label && label.StartsWith("Refresh Inbox for ", StringComparison.Ordinal)
            && label.Contains("alice-gmail", StringComparison.Ordinal));
        await gmailRefresh.ClickAsync(new MouseEventArgs());
        Assert.Equal(1, refreshCount);
        var jobs = await test.Orchestrator.GetAllAsync();
        // Earlier syncs that seeded the Inbox have finished; only the refresh is queued.
        var refresh = Assert.Single(jobs, job => job.Kind == MailJobKinds.SyncInbox && job.Status == WorkItemStatus.Queued);
        Assert.Equal((MailJobKinds.SyncInbox, gmail, WorkItemStatus.Queued), (refresh.Kind, refresh.ConnectionAlias, refresh.Status));
        paneContext = paneContext with { WorkItems = jobs };
        tab.Render(parameters => parameters
            .Add(component => component.Tabs, paneViews.Compose(paneContext))
            .Add(component => component.WorkItems, paneContext.WorkItems));
        await tab.Find(".today-sources-toggle").ClickAsync(new MouseEventArgs());
        tab.WaitForAssertion(() => Assert.Equal("Running · 1", tab.Find(".today-jobs-pill").TextContent.Trim()));

        var gmailMessage = Assert.Single(tab.FindAll(".today-message"), row => row.TextContent.Contains("Gmail needs a reply", StringComparison.Ordinal));
        await gmailMessage.QuerySelector(".today-row-actions button")!.ClickAsync(new MouseEventArgs());
        Assert.DoesNotContain("Gmail needs a reply", tab.Markup);
        Assert.Contains("Outlook needs action", tab.Markup);
        var handled = Assert.Single((await test.Inbox.GetOverviewAsync(new InboxQuery(Mailbox: gmail), default)).Messages,
            message => message.MessageId == "shared");
        Assert.NotNull(handled.HandledAtUtc);
        Assert.False(handled.IsRead);
        Assert.Single((await test.Bob.GetRequiredService<ITayOsUser>().Mail.Inbox.GetTodayAsync(default)).NeedsYou.Messages);
        Assert.Empty(test.Provider.InboxReads);
        Assert.Empty(test.Provider.AttemptedWrites);
    }
}
