using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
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
    private static readonly ConnectedAccountAccess MailAndCalendar = MailAccountAccess.Read | CalendarAccountAccess.Read;
    private static readonly ConnectedAccountAccess GraphMailAndCalendar = MailAndCalendar | CalendarAccountAccess.Write;

    [PostgresFact]
    public async Task CalendarJobsKeepLastGoodSnapshotAndSettingsOwnedAcrossAccounts()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddCalendar().AddConnectedAccountState().AddSystemDbContextFactory().AddJobs();
        builder.RegisterTestAccountProviders();
        var services = builder.Services;
        await using var database = await postgres.CreateEmptyAsync();
        await using var model = services.BuildServiceProvider();
        var plugins = model.GetServices<IDbModelBuilderPlugin>().ToArray();
        var faults = new FaultInterceptor();
        var factory = database.CreateContextFactory(plugins, [faults]);
        await PostgresTestDatabase.ApplyMigrationsAsync(factory, services);
        var contexts = new OwnerContexts(factory);
        var signals = new JobSignals();
        var fake = new FakeMailProvider();
        var clock = new TestClock();
        var protection = new EphemeralDataProtectionProvider();
        var cache = new ProtectedJobData(protection);
        var changes = new OwnerChanges(clock, NullLogger<OwnerChanges>.Instance);
        var options = Options.Create(new JobRunnerOptions { LeaseDuration = TimeSpan.FromMinutes(1) });
        var systemJobs = new JobSystemStore(new SystemDbContextFactory(factory), options, changes, signals, cache);
        services.AddLogging();
        services.AddSingleton(changes);
        services.AddOwnerChanges();
        services.AddSingleton(factory);
        services.AddTaylorOsExecutionScopes();
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton(signals);
        services.AddSingleton(cache);
        services.AddSingleton<IDataProtectionProvider>(protection);
        services.AddSingleton<TimeProvider>(clock);
        services.AddHybridCache();
        services.AddSingleton<ISharedCache, SharedCache>();
        services.AddCalendarPaneInputs();
        services.AddOptions().AddSingleton<ConnectedAccountScopes>();
        // Tokens that expire during the test are renewed through the account binding, as in production.
        var settings = TestAccountProviders.Settings(key => key switch
        {
            "GRAPH_CLIENT_ID" => "ca4aef05-12ec-4a74-b1fa-6b18571f6a1a",
            "GRAPH_CLIENT_SECRET" => "synthetic-secret",
            "GRAPH_TENANT_ID" => "common",
            "GOOGLE_CLIENT_ID" => "synthetic-client.apps.googleusercontent.com",
            "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
            "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://accounts.example.test",
            _ => null
        });
        var graphClientId = settings.Find(ConnectedAccountProviders.Graph)!.Provider.ClientId;
        services.AddSingleton(settings);
        var refresher = Substitute.For<IDelegatedTokenRefresher>();
        refresher.RefreshAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(call =>
            call.Arg<DelegatedTokens>() with { AccessToken = "synthetic-refreshed-access", ExpiresAtUtc = clock.GetUtcNow().AddHours(1) });
        services.AddSingleton(refresher);
        services.AddHttpClient();
        services.AddKeyedSingleton<IAccountProvider>(ConnectedAccountProviders.Graph,
            (_, _) => new FakeCalendarAccountProvider(settings.Kind(ConnectedAccountProviders.Graph)!, fake, writes: true));
        services.AddKeyedSingleton<IAccountProvider>(ConnectedAccountProviders.Google,
            (_, _) => new FakeCalendarAccountProvider(settings.Kind(ConnectedAccountProviders.Google)!, fake));
        builder.TayOs.AddUserFeatures().AddAccountFeatures().AddAccountBindingClients().UseFakeAccountLinks();
        builder.TayOs.AddFeatureProvider<IUserFeatureContext, CalendarPaneInputs.Link>();
        await using var provider = services.BuildServiceProvider();
        await using var users = new OpenedUsers(provider);
        Task<AccountConnections> connections(Guid owner) => users.AccountsAsync(owner);
        var owner = await CreateOwnerAsync();
        var other = await CreateOwnerAsync();
        var graphAlias = await ConnectAsync(owner, ConnectedAccountProviders.Graph, "outlook");
        var secondAlias = await ConnectAsync(owner, ConnectedAccountProviders.Graph, "second-outlook");
        var otherAlias = await ConnectAsync(other, ConnectedAccountProviders.Graph, "outlook");
        var gmailAlias = await ConnectAsync(owner, ConnectedAccountProviders.Google, "gmail");
        var googleOwner = await CreateOwnerAsync();
        var googleAlias = await ConnectAsync(googleOwner, ConnectedAccountProviders.Google, "google-calendar", MailAndCalendar);
        await using var ownerUser = await OpenUserAsync(owner);
        await using var otherUser = await OpenUserAsync(other);
        await using var googleUser = await OpenUserAsync(googleOwner);
        var orchestrator = JobsFor(owner);
        ICalendarPaneSource calendars(Guid id) => (id == owner ? ownerUser : id == other ? otherUser : googleUser)
            .Features.Get<ICalendarPaneSource>()!;
        var googleMailbox = fake.Seed(googleOwner, "google-calendar", "Synthetic Google");
        var mailbox = fake.Seed(owner, "outlook", "Synthetic Outlook");
        var secondMailbox = fake.Seed(owner, "second-outlook", "Second Outlook");
        var otherMailbox = fake.Seed(other, "outlook", "Other Outlook");
        var now = clock.GetUtcNow();
        var first = new CalendarEvent("first", null, "First", now.AddHours(1), now.AddHours(2), null, null, "busy", "accepted", false);
        fake.SeedCalendars(mailbox, new ProviderCalendar("same-calendar-id", "Personal", [first]));
        fake.SeedCalendars(secondMailbox, new ProviderCalendar("same-calendar-id", "Work", [first with { Title = "Second account" }]));
        fake.SeedCalendars(otherMailbox, new ProviderCalendar("same-calendar-id", "Other personal", [first with { Title = "Other owner" }]));
        fake.SeedCalendars(googleMailbox, new ProviderCalendar("primary", "Google primary", [first with { Title = "Google event" }]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(owner, gmailAlias));
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(other, graphAlias));
        // A scheduled refresh and a manual one of the same connection share a job.
        var schedulingTime = TimeProvider.System.GetUtcNow();
        var recent = schedulingTime.AddMinutes(-15);
        var due = Assert.Single(await systemJobs.ListDueAsync(CalendarJobKinds.SyncCalendar, recent, schedulingTime, default),
            due => due.OwnerId == owner && due.Alias == graphAlias);
        var scheduled = await orchestrator.QueueAsync(new TabWorkRequest($"account-sync:SyncCalendar:{due.Alias}:0", "Today",
            "Scheduled calendar refresh", Kind: CalendarJobKinds.SyncCalendar, ConnectionAlias: due.Alias));
        Assert.Equal(scheduled.Id, (await QueueAsync(owner, graphAlias)).Id);
        await RunNextAsync();
        await QueueAsync(owner, secondAlias);
        await RunNextAsync();
        await QueueAsync(other, otherAlias);
        await RunNextAsync();
        // A Gmail connection with calendar access syncs its Google calendars the same way, but can't be changed.
        await QueueAsync(googleOwner, googleAlias);
        await RunNextAsync();
        var google = Assert.Single(await calendars(googleOwner).ReadAsync(default));
        Assert.Equal("Google event", Assert.Single(Assert.Single(google.Included!.Calendars).Events).Title);
        Assert.False(google.SupportsChanges);
        Assert.True((await ReadCalendarAccountAsync(graphAlias)).SupportsChanges);
        // Synced connections aren't due again within the interval.
        Assert.DoesNotContain(await systemJobs.ListDueAsync(CalendarJobKinds.SyncCalendar, recent, schedulingTime, default),
            due => due.Alias == graphAlias || due.Alias == secondAlias || due.Alias == otherAlias || due.Alias == googleAlias);

        var saved = await ReadCalendarAccountAsync(graphAlias);
        Assert.Equal(now, saved.SyncedAt);
        Assert.Equal(first, Assert.Single(Assert.Single(saved.Included!.Calendars).Events));
        Assert.False(await calendars(other).SetIncludedAsync(graphAlias, "same-calendar-id", false, default));
        Assert.False(await calendars(owner).SetIncludedAsync(graphAlias, "missing-calendar-id", false, default));
        await using (var ui = new BunitContext())
        {
            ui.Services.AddSingleton(new TodayPaneFeatures(Mail: true, Calendar: true, News: false));
            var user = ui.CascadeUser(owner, ownerUser.Changes);
            user.Features.Set(calendars(owner));
            user.Features.Set(orchestrator);
            ui.Services.AddSingleton(settings);
            // No mailbox is connected; Today shows only the agenda.
            var inbox = Substitute.For<IMailInbox>();
            inbox.GetTodayAsync(default).ReturnsForAnyArgs(new InboxToday([], new(InboxGroup.NeedsYou, 0, [])));
            var briefings = Substitute.For<IInboxBriefings>();
            briefings.MailboxesAsync(default).ReturnsForAnyArgs([]);
            var mail = Substitute.For<IUserMail>();
            mail.Inbox.Returns(inbox);
            mail.Briefings.Returns(briefings);
            user.Features.Set(mail);
            ui.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
            ui.Services.AddSharedPaneInputs().AddTodayPaneInputs()
                .AddPaneView<TodayPaneView>();
            ui.Services.AddLogging();
            ui.Services.AddSingleton<TimeProvider>(clock);
            ui.Services.AddSingleton<ILogger<TodayTab>>(NullLogger<TodayTab>.Instance);
            ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
            ui.JSInterop.SetupModule("./_content/TayOs.Panes/today.js").Setup<string>("getTimeZone").SetResult("America/Los_Angeles");
            ui.SetupCardPreferences();
            await new TodayPaneInputs.Link().BindAsync(user, ui.Services);
            var tab = ui.Render<TodayTab>(parameters =>
                parameters.Add(component => component.Context, new PaneViewContext([], null, default, default, OwnerId: owner)));
            // The zone shows in the command bar before the calendars finish loading, so wait for the agenda itself.
            tab.WaitForAssertion(() => Assert.NotEmpty(tab.FindAll(".agenda-event")));
            Assert.Contains("Time zone: America/Los_Angeles", tab.Markup);
            Assert.Contains("First", tab.Markup);
            Assert.Contains("Second account", tab.Markup);
            Assert.DoesNotContain("Other owner", tab.Markup);
            // Deselecting a calendar (in Settings > Accounts) hides it from an open Today without a reload.
            Assert.True(await tab.InvokeAsync(() => calendars(owner)
                .SetIncludedAsync(graphAlias, "same-calendar-id", false, default)));
            tab.WaitForAssertion(() =>
            {
                Assert.DoesNotContain("First", tab.Markup);
                Assert.Contains("Second account", tab.Markup);
            });
        }
        Assert.Empty((await ReadCalendarAccountAsync(graphAlias)).Included!.Calendars);
        Assert.Single((await ReadCalendarAccountAsync(secondAlias)).Included!.Calendars);
        Assert.Single(Assert.Single(await calendars(other).ReadAsync(default)).Included!.Calendars);

        clock.Now = now.AddHours(1);
        fake.SetCalendarFailure(mailbox, AccountProviderFailure.Transient);
        await QueueAsync(owner, graphAlias);
        var failure = await Assert.ThrowsAsync<TransientJobException>(RunNextAsync);
        Assert.Equal("calendar_unavailable", failure.ErrorCode);
        var stillSaved = await ReadCalendarAccountAsync(graphAlias);
        Assert.Equal(now, stillSaved.SyncedAt);
        Assert.Equal(first, Assert.Single(Assert.Single(stillSaved.Snapshot!.Calendars).Events));
        Assert.Empty(stillSaved.Included!.Calendars);
        Assert.Equal("Other owner", Assert.Single(Assert.Single(Assert.Single(await calendars(other).ReadAsync(default))
            .Snapshot!.Calendars).Events).Title);

        // Reconnecting after the job reads the revision but before it binds must not ask for another reconnect.
        await QueueAsync(owner, graphAlias);
        faults.ArmBefore(sql => sql.Contains("FROM microsoft.accounts", StringComparison.Ordinal)
            && sql.Contains("\"ProtectedTokens\"", StringComparison.Ordinal) && sql.Contains("LIMIT 2", StringComparison.Ordinal),
            async () =>
            {
                var accounts = await connections(owner);
                var target = await accounts.GetReconnectTargetAsync(ConnectedAccountProviders.Graph, graphAlias, default);
                Assert.Equal("reconnected", await accounts.SaveAsync(ConnectedAccountProviders.Graph, target, new("outlook", "outlook"),
                    new("synthetic-access", "synthetic-refresh", clock.GetUtcNow().AddMinutes(20), graphClientId), default,
                    access: GraphMailAndCalendar));
            });
        var superseded = await Assert.ThrowsAsync<JobFailedException>(RunNextAsync);
        Assert.Equal("calendar_connection_changed", superseded.ErrorCode);

        // Reconnecting bumps the cache generation: the old agenda is unreachable, while settings and freshness stay.
        var reconnected = await ReadCalendarAccountAsync(graphAlias);
        Assert.Null(reconnected.Snapshot);
        Assert.Equal(now, reconnected.SyncedAt);
        Assert.Contains("same-calendar-id", reconnected.Excluded);
        Assert.NotNull((await ReadCalendarAccountAsync(secondAlias)).Snapshot);

        // A revoked grant ends in Reconnect and bumps the generation; reconnecting clears that outcome so Today
        // can refresh the agenda again.
        fake.SetCalendarFailure(secondMailbox, AccountProviderFailure.ReconnectRequired);
        await QueueAsync(owner, secondAlias);
        var revoked = await Assert.ThrowsAsync<JobReconnectException>(RunNextAsync);
        Assert.Equal("calendar_reconnect", revoked.ErrorCode);
        Assert.Null((await ReadCalendarAccountAsync(secondAlias)).Snapshot);
        var secondTarget = await (await connections(owner)).GetReconnectTargetAsync(ConnectedAccountProviders.Graph, secondAlias, default);
        Assert.Equal("reconnected", await (await connections(owner)).SaveAsync(ConnectedAccountProviders.Graph, secondTarget,
            new("second-outlook", "second-outlook"),
            new("synthetic-access", "synthetic-refresh", clock.GetUtcNow().AddMinutes(20), graphClientId), default,
            access: GraphMailAndCalendar));
        var calendarJobs = (await orchestrator.GetAllAsync(default))
            .Where(job => job.Kind == CalendarJobKinds.SyncCalendar && job.ConnectionAlias == secondAlias).ToArray();
        Assert.DoesNotContain(calendarJobs, job => job.Status == WorkItemStatus.Reconnect);
        Assert.Contains(calendarJobs, job => job.Status == WorkItemStatus.Failed && job.Message.StartsWith("Reconnected.", StringComparison.Ordinal));

        // A reconnect whose grant lacks calendar access keeps mail but drops the account from calendars and refreshes.
        var mailOnlyTarget = await (await connections(owner)).GetReconnectTargetAsync(ConnectedAccountProviders.Graph, secondAlias, default);
        Assert.Equal("reconnected", await (await connections(owner)).SaveAsync(ConnectedAccountProviders.Graph, mailOnlyTarget,
            new("second-outlook", "second-outlook"),
            new("synthetic-access", "synthetic-refresh", clock.GetUtcNow().AddMinutes(20), graphClientId), default));
        Assert.Equal(MailAccountAccess.Read,
            Assert.Single(await (await connections(owner)).LoadAllAsync(default), a => a.ConnectionId == secondAlias).Access);
        Assert.DoesNotContain(await calendars(owner).ReadAsync(default), account => account.Id == secondAlias);
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(owner, secondAlias));

        async Task<CalendarAccount> ReadCalendarAccountAsync(string alias) =>
            Assert.Single(await calendars(owner).ReadAsync(default), account => account.Id == alias);

        async Task<Guid> CreateOwnerAsync()
        {
            var id = Guid.NewGuid();
            await using var db = contexts.CreateDbContext(id);
            db.Owners.Add(new OwnerRecord { Id = id });
            await db.SaveChangesAsync();
            return id;
        }

        async Task<string> ConnectAsync(Guid id, string providerName, string subject, ConnectedAccountAccess? capabilities = null)
        {
            Assert.Equal("connected", await (await connections(id)).SaveAsync(providerName, null, new(subject, subject),
                new("synthetic-access", "synthetic-refresh", clock.GetUtcNow().AddMinutes(20), settings.Find(providerName)!.Provider.ClientId), default,
                access: capabilities ?? (providerName == ConnectedAccountProviders.Graph ? GraphMailAndCalendar : MailAccountAccess.Read)));
            return Assert.Single(await (await connections(id)).GetStore(providerName).LoadAllAsync(default),
                a => a.DisplayName == subject).ConnectionId;
        }

        ValueTask<IOpenTayOsUser> OpenUserAsync(Guid id) => provider.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(id));

        IAgentOrchestratorService JobsFor(Guid id) => (id == owner ? ownerUser : id == other ? otherUser : googleUser).Jobs;

        Task<WorkItemProgress> QueueAsync(Guid id, string alias) => JobsFor(id).QueueAsync(new(Guid.NewGuid().ToString("N"), "Today", "Refresh calendar", Kind: CalendarJobKinds.SyncCalendar, ConnectionAlias: alias));

        async Task RunNextAsync()
        {
            var job = Assert.IsType<JobSnapshot>(await systemJobs.ClaimAsync(default));
            await using var user = await OpenUserAsync(job.OwnerId);
            var jobServices = Services(user);
            var handler = Assert.Single(jobServices.GetServices<JobRegistration>(), registration => registration.Kind == job.Kind);
            JobOutcome outcome;
            try
            {
                outcome = await handler.RunAsync(jobServices.GetRequiredService<IJobHandlerResolver>(), job.Payload,
                    new WorkerJobContext(job, user, handler.Connection, systemJobs), default);
            }
            catch (JobFailureException ex)
            {
                // Release the lane, as JobWorker does, so later jobs can be claimed.
                Assert.True(await systemJobs.FinishAsync(job, ex is JobReconnectException ? WorkItemStatus.Reconnect : WorkItemStatus.Failed,
                    ex.Message, ex.ErrorCode, null, TimeSpan.Zero, default));
                throw;
            }
            Assert.True(await systemJobs.FinishAsync(job, WorkItemStatus.Completed, outcome.Message, null, outcome.Result, TimeSpan.Zero, default));
        }
    }

    private static IServiceProvider Services(ITayOsUser user) => ((IServiceScope)user).ServiceProvider;

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 3, 9, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
