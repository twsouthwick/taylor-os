using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.Today;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class CalendarSyncTests(PostgresFixture postgres)
{
    private const ConnectedAccountCapabilities MailAndCalendar = ConnectedAccountCapabilities.Mail | ConnectedAccountCapabilities.Calendar;
    [PostgresFact]
    public async Task CalendarJobsKeepLastGoodSnapshotAndSettingsOwnedAcrossAccounts()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var contexts = new OwnerScopedDbContextFactory(factory);
        var signals = new JobSignals();
        var fake = new FakeEmailProvider();
        var clock = new TestClock();
        var protection = new EphemeralDataProtectionProvider();
        var cache = new ProtectedCache(protection);
        var connections = new ConnectedAccountStore(contexts, protection, clock, signals);
        var queue = new PostgresJobQueue(factory, contexts, Options.Create(new JobRunnerOptions { LeaseDuration = TimeSpan.FromMinutes(1) }), signals, cache);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(contexts);
        services.AddSingleton<IConnectedAccountStore>(connections);
        services.AddSingleton<IDataProtectionProvider>(protection);
        services.AddSingleton<TimeProvider>(clock);
        services.AddHybridCache();
        services.AddSingleton<ISharedCache, SharedCache>();
        SyncCalendarJobHandler.Register(services);
        services.AddCalendarPaneInputs();
        services.AddSingleton<IOutlookCalendarProvider>(fake);
        services.AddSingleton<IGoogleCalendarProvider>(fake);
        await using var provider = services.BuildServiceProvider();
        var orchestrator = new PostgresAgentOrchestrator(queue, provider.GetServices<JobHandlerRegistration>());
        var calendars = provider.GetRequiredService<ICalendarPaneSource>();
        var owner = await CreateOwnerAsync();
        var other = await CreateOwnerAsync();
        var graphAlias = await ConnectAsync(owner, ConnectedAccountSettings.Graph, "outlook");
        var secondAlias = await ConnectAsync(owner, ConnectedAccountSettings.Graph, "second-outlook");
        var otherAlias = await ConnectAsync(other, ConnectedAccountSettings.Graph, "outlook");
        var gmailAlias = await ConnectAsync(owner, ConnectedAccountSettings.Google, "gmail");
        var googleOwner = await CreateOwnerAsync();
        var googleAlias = await ConnectAsync(googleOwner, ConnectedAccountSettings.Google, "google-calendar", MailAndCalendar);
        var googleMailbox = fake.Seed(googleOwner, "google-calendar", "Synthetic Google");
        var mailbox = fake.Seed(owner, "outlook", "Synthetic Outlook");
        var secondMailbox = fake.Seed(owner, "second-outlook", "Second Outlook");
        var otherMailbox = fake.Seed(other, "outlook", "Other Outlook");
        var now = clock.GetUtcNow();
        var first = new CalendarEvent("first", null, "First", now.AddHours(1), now.AddHours(2), null, null, "busy", "accepted", false);
        fake.SeedCalendars(mailbox, new OutlookCalendar("same-calendar-id", "Personal", [first]));
        fake.SeedCalendars(secondMailbox, new OutlookCalendar("same-calendar-id", "Work", [first with { Title = "Second account" }]));
        fake.SeedCalendars(otherMailbox, new OutlookCalendar("same-calendar-id", "Other personal", [first with { Title = "Other owner" }]));
        fake.SeedCalendars(googleMailbox, new OutlookCalendar("primary", "Google primary", [first with { Title = "Google event" }]));

        // Every new connection with calendar access, and only those, is listed for its first calendar refresh.
        var firstSyncs = await queue.ListFirstCalendarSyncsAsync(default);
        Assert.Contains(firstSyncs, due => due.OwnerId == owner && due.Alias == graphAlias);
        Assert.Contains(firstSyncs, due => due.OwnerId == owner && due.Alias == secondAlias);
        Assert.Contains(firstSyncs, due => due.OwnerId == other && due.Alias == otherAlias);
        Assert.Contains(firstSyncs, due => due.OwnerId == googleOwner && due.Alias == googleAlias);
        Assert.DoesNotContain(firstSyncs, due => due.Alias == gmailAlias);

        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(owner, gmailAlias));
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(other, graphAlias));
        // A first refresh for an outdated grant revision is rejected, and refreshes of one connection share a job.
        await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.QueueAsync(owner, new("stale-first-sync", "Today",
            "Initial calendar refresh", Kind: JobKind.SyncCalendar, ConnectionAlias: graphAlias) { FirstCalendarSyncRevision = Guid.NewGuid() }));
        var due = Assert.Single(firstSyncs, due => due.Alias == graphAlias);
        var firstRefresh = await orchestrator.QueueAsync(owner, new(PostgresJobQueue.FirstCalendarSyncRequestId(due.Alias, due.Revision),
            "Today", "Initial calendar refresh", Kind: JobKind.SyncCalendar, ConnectionAlias: graphAlias) { FirstCalendarSyncRevision = due.Revision });
        Assert.Equal(firstRefresh.Id, (await QueueAsync(owner, graphAlias)).Id);
        await RunNextAsync();
        await QueueAsync(owner, secondAlias);
        await RunNextAsync();
        await QueueAsync(other, otherAlias);
        await RunNextAsync();
        // A Gmail connection with calendar access syncs its Google calendars the same way, but can't be changed.
        await QueueAsync(googleOwner, googleAlias);
        await RunNextAsync();
        var google = Assert.Single(await calendars.ReadAsync(googleOwner, default));
        Assert.Equal("Google event", Assert.Single(Assert.Single(google.Included!.Calendars).Events).Title);
        Assert.False(google.SupportsChanges);
        Assert.True((await ReadCalendarAccountAsync(graphAlias)).SupportsChanges);
        Assert.DoesNotContain(await queue.ListFirstCalendarSyncsAsync(default),
            due => due.OwnerId == owner || due.OwnerId == other || due.OwnerId == googleOwner);

        var saved = await ReadCalendarAccountAsync(graphAlias);
        Assert.Equal(now, saved.SyncedAt);
        Assert.Equal(first, Assert.Single(Assert.Single(saved.Included!.Calendars).Events));
        Assert.False(await calendars.SetIncludedAsync(other, graphAlias, "same-calendar-id", false, default));
        Assert.False(await calendars.SetIncludedAsync(owner, graphAlias, "missing-calendar-id", false, default));
        await using (var ui = new BunitContext())
        {
            ui.Services.AddSingleton(calendars);
            ui.Services.AddSharedPaneInputs().AddCalendarPaneInputs().AddTodayPaneInputs().AddPaneView<TodayPaneView>();
            ui.Services.AddSingleton(new InboxStore(contexts, clock, cache));
            ui.Services.AddSingleton(new InboxBriefingStore(contexts, cache, clock));
            ui.Services.AddLogging();
            ui.Services.AddSingleton<IAgentOrchestratorService>(orchestrator);
            ui.Services.AddSingleton<TimeProvider>(clock);
            ui.Services.AddSingleton<ILogger<TodayTab>>(NullLogger<TodayTab>.Instance);
            ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
            ui.JSInterop.SetupModule("./_content/TayOs.Panes/today.js").Setup<string>("getTimeZone").SetResult("America/Los_Angeles");
            var tab = ui.Render<TodayTab>(parameters =>
                parameters.Add(component => component.Context, new PaneViewContext([], null, default, default)));
            // The zone shows in the command bar before the calendars finish loading, so wait for the agenda itself.
            tab.WaitForAssertion(() => Assert.NotEmpty(tab.FindAll(".agenda-event")));
            Assert.Contains("Time zone: America/Los_Angeles", tab.Markup);
            Assert.Contains("First", tab.Markup);
            Assert.Contains("Second account", tab.Markup);
            Assert.DoesNotContain("Other owner", tab.Markup);
            await tab.Find(".today-sources-toggle").ClickAsync(new());
            var personal = Assert.Single(tab.FindAll("label.calendar-inclusion"),
                label => label.TextContent.Contains("Include Personal", StringComparison.Ordinal));
            await personal.QuerySelector("input")!.ChangeAsync(new ChangeEventArgs { Value = false });
            await tab.Find(".today-sources-toggle").ClickAsync(new());
            Assert.DoesNotContain("First", tab.Markup);
            Assert.Contains("Second account", tab.Markup);
        }
        Assert.Empty((await ReadCalendarAccountAsync(graphAlias)).Included!.Calendars);
        Assert.Single((await ReadCalendarAccountAsync(secondAlias)).Included!.Calendars);
        Assert.Single(Assert.Single(await calendars.ReadAsync(other, default)).Included!.Calendars);

        clock.Now = now.AddHours(1);
        fake.SetCalendarFailure(mailbox, EmailProviderFailure.Transient);
        await QueueAsync(owner, graphAlias);
        var failure = await Assert.ThrowsAsync<TransientJobException>(RunNextAsync);
        Assert.Equal("calendar_unavailable", failure.ErrorCode);
        var stillSaved = await ReadCalendarAccountAsync(graphAlias);
        Assert.Equal(now, stillSaved.SyncedAt);
        Assert.Equal(first, Assert.Single(Assert.Single(stillSaved.Snapshot!.Calendars).Events));
        Assert.Empty(stillSaved.Included!.Calendars);
        Assert.Equal("Other owner", Assert.Single(Assert.Single(Assert.Single(await calendars.ReadAsync(other, default))
            .Snapshot!.Calendars).Events).Title);

        // Reconnecting bumps the cache generation: the old agenda is unreachable, while settings and freshness stay.
        var target = await connections.GetReconnectTargetAsync(owner, ConnectedAccountSettings.Graph, graphAlias, default);
        Assert.Equal("reconnected", await connections.SaveAsync(owner, ConnectedAccountSettings.Graph, target, new("outlook", "outlook"),
            new("synthetic-access", "synthetic-refresh", clock.GetUtcNow().AddMinutes(20), "synthetic-client"), default,
            capabilities: MailAndCalendar));
        var reconnected = await ReadCalendarAccountAsync(graphAlias);
        Assert.Null(reconnected.Snapshot);
        Assert.Equal(now, reconnected.SyncedAt);
        Assert.Contains("same-calendar-id", reconnected.Excluded);
        Assert.NotNull((await ReadCalendarAccountAsync(secondAlias)).Snapshot);

        // A revoked grant ends in Reconnect and bumps the generation; reconnecting clears that outcome so Today
        // can refresh the agenda again.
        fake.SetCalendarFailure(secondMailbox, EmailProviderFailure.ReconnectRequired);
        await QueueAsync(owner, secondAlias);
        var revoked = await Assert.ThrowsAsync<JobReconnectException>(RunNextAsync);
        Assert.Equal("calendar_reconnect", revoked.ErrorCode);
        Assert.Null((await ReadCalendarAccountAsync(secondAlias)).Snapshot);
        var secondTarget = await connections.GetReconnectTargetAsync(owner, ConnectedAccountSettings.Graph, secondAlias, default);
        Assert.Equal("reconnected", await connections.SaveAsync(owner, ConnectedAccountSettings.Graph, secondTarget,
            new("second-outlook", "second-outlook"),
            new("synthetic-access", "synthetic-refresh", clock.GetUtcNow().AddMinutes(20), "synthetic-client"), default,
            capabilities: MailAndCalendar));
        var calendarJobs = (await orchestrator.GetAllAsync(owner, default))
            .Where(job => job.Kind == JobKind.SyncCalendar && job.ConnectionAlias == secondAlias).ToArray();
        Assert.DoesNotContain(calendarJobs, job => job.Status == WorkItemStatus.Reconnect);
        Assert.Contains(calendarJobs, job => job.Status == WorkItemStatus.Failed && job.Message.StartsWith("Reconnected.", StringComparison.Ordinal));

        // A reconnect whose grant lacks calendar access keeps mail but drops the account from calendars and refreshes.
        var mailOnlyTarget = await connections.GetReconnectTargetAsync(owner, ConnectedAccountSettings.Graph, secondAlias, default);
        Assert.Equal("reconnected", await connections.SaveAsync(owner, ConnectedAccountSettings.Graph, mailOnlyTarget,
            new("second-outlook", "second-outlook"),
            new("synthetic-access", "synthetic-refresh", clock.GetUtcNow().AddMinutes(20), "synthetic-client"), default));
        Assert.Equal(ConnectedAccountCapabilities.Mail,
            Assert.Single(await connections.ListAsync(owner, default), a => a.Id == secondAlias).Capabilities);
        Assert.DoesNotContain(await calendars.ReadAsync(owner, default), account => account.Id == secondAlias);
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(owner, secondAlias));

        async Task<CalendarAccount> ReadCalendarAccountAsync(string alias) =>
            Assert.Single(await calendars.ReadAsync(owner, default), account => account.Id == alias);

        async Task<Guid> CreateOwnerAsync()
        {
            var id = Guid.NewGuid();
            await using var db = contexts.CreateDbContext(id);
            db.Owners.Add(new OwnerRecord { Id = id });
            await db.SaveChangesAsync();
            return id;
        }

        async Task<string> ConnectAsync(Guid id, string providerName, string subject, ConnectedAccountCapabilities? capabilities = null)
        {
            Assert.Equal("connected", await connections.SaveAsync(id, providerName, null, new(subject, subject),
                new("synthetic-access", "synthetic-refresh", clock.GetUtcNow().AddMinutes(20), "synthetic-client"), default,
            capabilities: capabilities ?? (providerName == ConnectedAccountSettings.Graph ? MailAndCalendar : ConnectedAccountCapabilities.Mail)));
            return Assert.Single(await connections.ListAsync(id, default),
                a => a.Provider == providerName && a.DisplayName == subject).Id;
        }

        Task<WorkItemProgress> QueueAsync(Guid id, string alias) => orchestrator.QueueAsync(id,
            new(Guid.NewGuid().ToString("N"), "Today", "Refresh calendar", Kind: JobKind.SyncCalendar, ConnectionAlias: alias));

        async Task RunNextAsync()
        {
            var job = Assert.IsType<JobSnapshot>(await queue.ClaimAsync(default));
            await using var scope = provider.CreateAsyncScope();
            var handler = Assert.Single(scope.ServiceProvider.GetServices<JobHandlerRegistration>());
            JobOutcome outcome;
            try
            {
                outcome = await handler.RunAsync(scope.ServiceProvider, job.Payload, new JobExecution(job, queue), default);
            }
            catch (JobFailureException ex)
            {
                // Release the lane, as JobWorker does, so later jobs can be claimed.
                Assert.True(await queue.FinishAsync(job, ex is JobReconnectException ? WorkItemStatus.Reconnect : WorkItemStatus.Failed,
                    ex.Message, ex.ErrorCode, null, TimeSpan.Zero, default));
                throw;
            }
            Assert.True(await queue.FinishAsync(job, WorkItemStatus.Completed, outcome.Message, null, outcome.Result, TimeSpan.Zero, default));
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 3, 9, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
