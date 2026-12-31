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
public sealed class CalendarSyncTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly ConnectedAccountAccess MailAndCalendar = MailAccountAccess.Read | CalendarAccountAccess.Read;
    private static readonly ConnectedAccountAccess GraphMailAndCalendar = MailAndCalendar | CalendarAccountAccess.Write;
    private readonly FaultInterceptor _faults = new();
    private readonly FakeMailProvider _fake = new();
    private readonly TestClock _clock = new();
    private PostgresTestDatabase? _database;
    private OwnerContexts _contexts = null!;
    private JobSystemStore _systemJobs = null!;
    private ServiceProvider? _provider;
    private OpenedUsers? _users;
    private ConnectedAccountSettings _settings = null!;

    public async Task InitializeAsync()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.TayOs.AddCalendar().AddConnectedAccountState().AddSystemDbContextFactory().AddJobs();
        builder.RegisterTestAccountProviders();
        var services = builder.Services;
        _database = await postgres.CreateEmptyAsync();
        await using var model = services.BuildServiceProvider();
        var plugins = model.GetServices<IDbModelBuilderPlugin>().ToArray();
        var factory = _database.CreateContextFactory(plugins, [_faults]);
        await PostgresTestDatabase.ApplyMigrationsAsync(factory, services);
        _contexts = new OwnerContexts(factory);
        var signals = new JobSignals();
        var protection = new EphemeralDataProtectionProvider();
        var cache = new ProtectedJobData(protection);
        var changes = new OwnerChanges(_clock, NullLogger<OwnerChanges>.Instance);
        var options = Options.Create(new JobRunnerOptions { LeaseDuration = TimeSpan.FromMinutes(1) });
        _systemJobs = new JobSystemStore(new SystemDbContextFactory(factory), options, changes, signals, cache);
        services.AddLogging();
        services.AddSingleton(changes);
        services.AddOwnerChanges();
        services.AddSingleton(factory);
        services.AddTaylorOsExecutionScopes();
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton(signals);
        services.AddSingleton(cache);
        services.AddSingleton<IDataProtectionProvider>(protection);
        services.AddSingleton<TimeProvider>(_clock);
        services.AddHybridCache();
        services.AddSingleton<ISharedCache, SharedCache>();
        services.AddCalendarPaneInputs();
        services.AddOptions().AddSingleton<ConnectedAccountScopes>();
        // Tokens that expire during the test are renewed through the account binding, as in production.
        _settings = TestAccountProviders.Settings(key => key switch
        {
            "GRAPH_CLIENT_ID" => "ca4aef05-12ec-4a74-b1fa-6b18571f6a1a",
            "GRAPH_CLIENT_SECRET" => "synthetic-secret",
            "GRAPH_TENANT_ID" => "common",
            "GOOGLE_CLIENT_ID" => "synthetic-client.apps.googleusercontent.com",
            "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
            "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => "https://accounts.example.test",
            _ => null
        });
        services.AddSingleton(_settings);
        var refresher = Substitute.For<IDelegatedTokenRefresher>();
        refresher.RefreshAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(call =>
            call.Arg<DelegatedTokens>() with { AccessToken = "synthetic-refreshed-access", ExpiresAtUtc = _clock.GetUtcNow().AddHours(1) });
        services.AddSingleton(refresher);
        services.AddHttpClient();
        services.AddKeyedSingleton<IAccountProvider>(ConnectedAccountProviders.Graph,
            (_, _) => new FakeCalendarAccountProvider(_settings.Kind(ConnectedAccountProviders.Graph)!, _fake, writes: true));
        services.AddKeyedSingleton<IAccountProvider>(ConnectedAccountProviders.Google,
            (_, _) => new FakeCalendarAccountProvider(_settings.Kind(ConnectedAccountProviders.Google)!, _fake));
        builder.TayOs.AddUserFeatures().AddAccountFeatures().AddAccountBindingClients().UseFakeAccountLinks();
        builder.TayOs.AddFeatureProvider<IUserFeatureContext, CalendarPaneInputs.Link>();
        _provider = services.BuildServiceProvider();
        _users = new OpenedUsers(_provider);
    }

    [PostgresTheory]
    [InlineData("outlook", "First", ConnectedAccountProviders.Graph, true, true)]
    [InlineData("second-outlook", "Second account", ConnectedAccountProviders.Graph, true, true)]
    [InlineData("other-outlook", "Other owner", ConnectedAccountProviders.Graph, true, true)]
    [InlineData("google-calendar", "Google event", ConnectedAccountProviders.Google, true, true)]
    [InlineData("gmail", "Mail only", ConnectedAccountProviders.Google, false, true)]
    [InlineData("outlook", "Other owner", ConnectedAccountProviders.Graph, true, false)]
    public async Task OnlyOwnedCalendarAccountsCanQueueARefreshAndTheirJobsCoalesceUntilDue(
        string subject, string title, string provider, bool hasCalendarAccess, bool isOwned)
    {
        // Arrange
        var owner = await CreateOwnerAsync();
        var accountOwner = isOwned ? owner : await CreateOwnerAsync();
        var supportsChanges = provider == ConnectedAccountProviders.Graph;
        var alias = await ConnectAsync(accountOwner, provider, subject, hasCalendarAccess
            ? supportsChanges ? GraphMailAndCalendar : MailAndCalendar
            : MailAccountAccess.Read);
        var expected = SeedCalendar(accountOwner, subject, title, supportsChanges ? "same-calendar-id" : "primary");
        await using var user = await OpenUserAsync(owner);
        var now = TimeProvider.System.GetUtcNow();
        Task<IReadOnlyList<AccountSyncDue>> ReadDueAsync() =>
            _systemJobs.ListDueAsync(CalendarJobKinds.SyncCalendar, now.AddMinutes(-15), now, default);

        // Act
        var initiallyDue = (await ReadDueAsync()).Where(due => due.OwnerId == owner && due.Alias == alias).ToArray();
        var accountToSchedule = initiallyDue.Length > 0 ? await user.ReadAccountAsync(alias, default) : null;
        var scheduled = accountToSchedule?.Features.Get<ICalendarReadFeature>() is not null ? await user.Jobs.QueueAsync(
            new($"account-sync:SyncCalendar:{alias}:0", "Today", "Scheduled calendar refresh", Kind: CalendarJobKinds.SyncCalendar,
                ConnectionAlias: alias)) : null;
        WorkItemProgress? manual = null;
        var rejected = await Record.ExceptionAsync(async () =>
        {
            manual = await QueueAsync(user, alias);
        });
        if (manual is not null)
            await RunNextAsync();
        var jobs = await user.JobQueue.ListAsync(default);
        var saved = await Calendars(user).ReadAsync(default);
        var dueAfterSync = await ReadDueAsync();

        // Assert
        if (!hasCalendarAccess || !isOwned)
        {
            Assert.Null(scheduled);
            Assert.IsType<InvalidOperationException>(rejected);
            Assert.Empty(jobs);
            Assert.DoesNotContain(saved, account => account.Id == alias);
            return;
        }
        Assert.DoesNotContain(dueAfterSync, due => due.OwnerId == owner && due.Alias == alias);
        Assert.Single(initiallyDue);
        Assert.Null(rejected);
        Assert.NotNull(scheduled);
        Assert.NotNull(manual);
        Assert.Equal(scheduled.Id, manual.Id);
        Assert.Single(jobs);
        var account = Assert.Single(saved);
        Assert.Equal(alias, account.Id);
        Assert.Equal(supportsChanges, account.SupportsChanges);
        Assert.Equal(_clock.GetUtcNow(), account.SyncedAt);
        Assert.Equal(expected, Assert.Single(Assert.Single(account.Included!.Calendars).Events));
    }

    [PostgresFact]
    public async Task DeselectingACalendarUpdatesTodayAndRevokesOnlyItsAgentGrant()
    {
        // Arrange
        var owner = await CreateOwnerAsync();
        var other = await CreateOwnerAsync();
        var graphAlias = await ConnectAsync(owner, ConnectedAccountProviders.Graph, "outlook");
        var secondAlias = await ConnectAsync(owner, ConnectedAccountProviders.Graph, "second-outlook");
        var otherAlias = await ConnectAsync(other, ConnectedAccountProviders.Graph, "outlook");
        await using var ownerUser = await OpenUserAsync(owner);
        await using var otherUser = await OpenUserAsync(other);
        await using var outsider = await OpenUserAsync(await CreateOwnerAsync());
        SeedCalendar(owner, "outlook", "First", calendarName: "Primary");
        SeedCalendar(owner, "second-outlook", "Second account");
        SeedCalendar(other, "outlook", "Other owner");
        await SyncAsync(ownerUser, graphAlias);
        await SyncAsync(ownerUser, secondAlias);
        await SyncAsync(otherUser, otherAlias);
        await using var ui = new BunitContext();
        var tab = await RenderTodayAsync(ui, owner, ownerUser);
        tab.WaitForState(() => tab.FindAll(".agenda-event").Count > 0);
        var initialAgendaEvents = tab.FindAll(".agenda-event").Count;
        var initialMarkup = tab.Markup;
        const string calendarId = "same-calendar-id";
        var agenda = ownerUser.CalendarAgenda;
        var otherAgenda = otherUser.CalendarAgenda;
        var scope = ownerUser.CalendarAgentScope;
        var firstSelectionResult = await agenda.ReadIncludedCalendarAsync(graphAlias, calendarId, default);
        var firstGrantResult = await scope.ResolveAsync(graphAlias, calendarId, default);
        var unknownSelection = await agenda.ReadIncludedCalendarAsync(graphAlias, "missing-calendar-id", default);
        var otherSelection = await otherAgenda.ReadIncludedCalendarAsync(graphAlias, calendarId, default);
        var otherOptions = await outsider.CalendarAgentScope.ListAsync(default);
        var otherGrant = await otherUser.CalendarAgentScope.ResolveAsync(graphAlias, calendarId, default);
        var options = await scope.ListAsync(default);

        // Act
        var changedByOtherOwner = await Calendars(otherUser).SetIncludedAsync(graphAlias, calendarId, false, default);
        var changedMissing = await Calendars(ownerUser).SetIncludedAsync(graphAlias, "missing-calendar-id", false, default);
        var deselected = await tab.InvokeAsync(() => Calendars(ownerUser).SetIncludedAsync(graphAlias, calendarId, false, default));
        tab.WaitForState(() => !tab.Markup.Contains("First", StringComparison.Ordinal)
            && tab.Markup.Contains("Second account", StringComparison.Ordinal));
        var deselectedMarkup = tab.Markup;
        var ownerAfterDeselect = await Calendars(ownerUser).ReadAsync(default);
        var otherAfterDeselect = await Calendars(otherUser).ReadAsync(default);
        var excludedSelection = await agenda.ReadIncludedCalendarAsync(graphAlias, calendarId, default);
        var excludedGrant = await scope.ResolveAsync(graphAlias, calendarId, default);
        var restored = await agenda.SetIncludedAsync(graphAlias, calendarId, included: true, default);
        var restoredSelection = await agenda.ReadIncludedCalendarAsync(graphAlias, calendarId, default);
        var restoredGrant = await scope.ResolveAsync(graphAlias, calendarId, default);

        // Assert
        Assert.NotSame(agenda, otherAgenda);
        var firstSelection = Assert.IsType<CalendarReadSelection>(firstSelectionResult);
        Assert.Equal("Primary", firstSelection.Calendar.Name);
        Assert.Null(unknownSelection);
        Assert.Null(otherSelection);
        Assert.Empty(otherOptions);
        Assert.Null(otherGrant);
        Assert.Contains(options, option => option.Alias == graphAlias && option.CalendarId == calendarId);
        var firstGrant = Assert.IsType<CalendarAgentGrant>(firstGrantResult);
        Assert.Equal(firstSelection.Revision, firstGrant.SelectionRevision);
        Assert.False(changedByOtherOwner);
        Assert.False(changedMissing);
        Assert.True(initialAgendaEvents > 0);
        Assert.Contains("Time zone: America/Los_Angeles", initialMarkup);
        Assert.Contains("First", initialMarkup);
        Assert.Contains("Second account", initialMarkup);
        Assert.DoesNotContain("Other owner", initialMarkup);
        Assert.True(deselected);
        Assert.DoesNotContain("First", deselectedMarkup);
        Assert.Contains("Second account", deselectedMarkup);
        var excluded = Assert.Single(ownerAfterDeselect, account => account.Id == graphAlias);
        Assert.Single(excluded.Snapshot!.Calendars);
        Assert.Empty(excluded.Included!.Calendars);
        Assert.Null(excludedSelection);
        Assert.Null(excludedGrant);
        Assert.Single(Assert.Single(ownerAfterDeselect, account => account.Id == secondAlias).Included!.Calendars);
        Assert.Single(Assert.Single(otherAfterDeselect).Included!.Calendars);
        Assert.True(restored);
        var reIncluded = Assert.IsType<CalendarReadSelection>(restoredSelection);
        Assert.NotEqual(firstSelection.Revision, reIncluded.Revision);
        Assert.Equal(firstGrant with { SelectionRevision = reIncluded.Revision }, restoredGrant);
    }

    private async Task<IRenderedComponent<TodayTab>> RenderTodayAsync(BunitContext ui, Guid owner, ITayOsUser ownerUser)
    {
        ui.Services.AddSingleton(new TodayPaneFeatures(Mail: true, Calendar: true, News: false));
        var user = ui.CascadeUser(owner, ownerUser.Changes);
        user.Features.Set(Calendars(ownerUser));
        user.Features.Set(ownerUser.Jobs);
        ui.Services.AddSingleton(_settings);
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
        ui.Services.AddSingleton<TimeProvider>(_clock);
        ui.Services.AddSingleton<ILogger<TodayTab>>(NullLogger<TodayTab>.Instance);
        ui.AddAuthorization().SetAuthorized("owner").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/today.js").Setup<string>("getTimeZone").SetResult("America/Los_Angeles");
        ui.SetupCardPreferences();
        await new TodayPaneInputs.Link().BindAsync(user, ui.Services);
        return ui.Render<TodayTab>(parameters =>
            parameters.Add(component => component.Context, new PaneViewContext([], null, default, default, OwnerId: owner)));
    }

    [PostgresFact]
    public async Task ATransientRefreshFailurePreservesTheLastGoodSnapshotAndSavedExclusion()
    {
        // Arrange
        var owner = await CreateOwnerAsync();
        var other = await CreateOwnerAsync();
        var graphAlias = await ConnectAsync(owner, ConnectedAccountProviders.Graph, "outlook");
        var otherAlias = await ConnectAsync(other, ConnectedAccountProviders.Graph, "outlook");
        await using var ownerUser = await OpenUserAsync(owner);
        await using var otherUser = await OpenUserAsync(other);
        var first = SeedCalendar(owner, "outlook", "First");
        SeedCalendar(other, "outlook", "Other owner");
        await SyncAsync(ownerUser, graphAlias);
        await SyncAsync(otherUser, otherAlias);
        await Calendars(ownerUser).SetIncludedAsync(graphAlias, "same-calendar-id", false, default);
        var now = _clock.GetUtcNow();
        _clock.Now = now.AddHours(1);
        _fake.SetCalendarFailure(new(owner, "outlook"), AccountProviderFailure.Transient);

        // Act
        var failure = await Record.ExceptionAsync(() => SyncAsync(ownerUser, graphAlias));
        var ownerAfterFailure = await Calendars(ownerUser).ReadAsync(default);
        var otherAfterFailure = await Calendars(otherUser).ReadAsync(default);

        // Assert
        Assert.Equal("calendar_unavailable", Assert.IsType<TransientJobException>(failure).ErrorCode);
        var stillSaved = Assert.Single(ownerAfterFailure, account => account.Id == graphAlias);
        Assert.Equal(now, stillSaved.SyncedAt);
        Assert.Equal(first, Assert.Single(Assert.Single(stillSaved.Snapshot!.Calendars).Events));
        Assert.Empty(stillSaved.Included!.Calendars);
        Assert.Equal("Other owner", Assert.Single(Assert.Single(Assert.Single(otherAfterFailure).Snapshot!.Calendars).Events).Title);

    }

    [PostgresFact]
    public async Task ReconnectingDuringRefreshSupersedesTheJobAndInvalidatesOnlyItsSnapshot()
    {
        // Arrange
        var owner = await CreateOwnerAsync();
        var graphAlias = await ConnectAsync(owner, ConnectedAccountProviders.Graph, "outlook");
        var secondAlias = await ConnectAsync(owner, ConnectedAccountProviders.Graph, "second-outlook");
        await using var ownerUser = await OpenUserAsync(owner);
        SeedCalendar(owner, "outlook", "First");
        SeedCalendar(owner, "second-outlook", "Second account");
        await SyncAsync(ownerUser, graphAlias);
        await SyncAsync(ownerUser, secondAlias);
        await Calendars(ownerUser).SetIncludedAsync(graphAlias, "same-calendar-id", false, default);
        var now = _clock.GetUtcNow();
        _clock.Now = now.AddHours(1);
        _fake.SetCalendarFailure(new(owner, "outlook"), AccountProviderFailure.Transient);
        await QueueAsync(ownerUser, graphAlias);
        string? reconnectDuringSync = null;
        _faults.ArmBefore(sql => sql.Contains("FROM microsoft.accounts", StringComparison.Ordinal)
            && sql.Contains("\"ProtectedTokens\"", StringComparison.Ordinal) && sql.Contains("LIMIT 2", StringComparison.Ordinal),
            async () => reconnectDuringSync = await ReconnectAsync(owner, graphAlias, "outlook", GraphMailAndCalendar));

        // Act
        var superseded = await Record.ExceptionAsync(RunNextAsync);
        var afterReconnect = await Calendars(ownerUser).ReadAsync(default);

        // Assert
        Assert.Equal("reconnected", reconnectDuringSync);
        Assert.Equal("calendar_connection_changed", Assert.IsType<JobFailedException>(superseded).ErrorCode);
        // Reconnecting makes the old agenda unreachable, while settings and freshness stay.
        var reconnected = Assert.Single(afterReconnect, account => account.Id == graphAlias);
        Assert.Null(reconnected.Snapshot);
        Assert.Equal(now, reconnected.SyncedAt);
        Assert.Contains("same-calendar-id", reconnected.Excluded);
        Assert.NotNull(Assert.Single(afterReconnect, account => account.Id == secondAlias).Snapshot);

    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconnectingACalendarAccountUpdatesItsSavedAccessAndRefreshEligibility(bool restoreCalendarAccess)
    {
        // Arrange
        var owner = await CreateOwnerAsync();
        var alias = await ConnectAsync(owner, ConnectedAccountProviders.Graph, "second-outlook");
        await using var ownerUser = await OpenUserAsync(owner);
        SeedCalendar(owner, "second-outlook", "Second account");
        await SyncAsync(ownerUser, alias);
        _fake.SetCalendarFailure(new(owner, "second-outlook"), AccountProviderFailure.ReconnectRequired);
        var revoked = await Record.ExceptionAsync(() => SyncAsync(ownerUser, alias));
        var afterRevocation = await Calendars(ownerUser).ReadAsync(default);

        // Act
        var reconnect = await ReconnectAsync(owner, alias, "second-outlook", restoreCalendarAccess ? GraphMailAndCalendar : null);
        var calendarJobs = (await ownerUser.Jobs.GetAllAsync(default))
            .Where(job => job.Kind == CalendarJobKinds.SyncCalendar && job.ConnectionAlias == alias).ToArray();
        var grants = await (await _users!.AccountsAsync(owner)).LoadAllAsync(default);
        var afterReconnect = await Calendars(ownerUser).ReadAsync(default);
        var denied = !restoreCalendarAccess ? await Record.ExceptionAsync(() => QueueAsync(ownerUser, alias)) : null;

        // Assert
        Assert.Equal("calendar_reconnect", Assert.IsType<JobReconnectException>(revoked).ErrorCode);
        Assert.Null(Assert.Single(afterRevocation, account => account.Id == alias).Snapshot);
        Assert.Equal("reconnected", reconnect);
        Assert.Equal(restoreCalendarAccess ? GraphMailAndCalendar : MailAccountAccess.Read,
            Assert.Single(grants, account => account.ConnectionId == alias).Access);
        if (restoreCalendarAccess)
        {
            Assert.Contains(afterReconnect, account => account.Id == alias);
            Assert.DoesNotContain(calendarJobs, job => job.Status == WorkItemStatus.Reconnect);
            Assert.Contains(calendarJobs, job => job.Status == WorkItemStatus.Failed && job.Message.StartsWith("Reconnected.", StringComparison.Ordinal));
        }
        else
        {
            Assert.DoesNotContain(afterReconnect, account => account.Id == alias);
            Assert.IsType<InvalidOperationException>(denied);
        }
    }

    private async Task<Guid> CreateOwnerAsync()
    {
        var id = Guid.NewGuid();
        await using var db = _contexts.CreateDbContext(id);
        db.Owners.Add(new OwnerRecord { Id = id });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<string> ConnectAsync(Guid id, string providerName, string subject, ConnectedAccountAccess? capabilities = null)
    {
        var accounts = await _users!.AccountsAsync(id);
        Assert.Equal("connected", await accounts.SaveAsync(providerName, null, new(subject, subject),
            Tokens(providerName), default,
            access: capabilities ?? (providerName == ConnectedAccountProviders.Graph ? GraphMailAndCalendar : MailAccountAccess.Read)));
        return Assert.Single(await accounts.GetStore(providerName).LoadAllAsync(default),
            a => a.DisplayName == subject).ConnectionId;
    }

    private async Task<string> ReconnectAsync(Guid owner, string alias, string subject, ConnectedAccountAccess? access = null)
    {
        const string provider = ConnectedAccountProviders.Graph;
        var accounts = await _users!.AccountsAsync(owner);
        var target = await accounts.GetReconnectTargetAsync(provider, alias, default);
        return await accounts.SaveAsync(provider, target, new(subject, subject), Tokens(provider), default, access: access);
    }

    private DelegatedTokens Tokens(string provider) =>
        new("synthetic-access", "synthetic-refresh", _clock.GetUtcNow().AddMinutes(20), _settings.Find(provider)!.Provider.ClientId);

    private CalendarEvent SeedCalendar(Guid owner, string subject, string title, string calendarId = "same-calendar-id",
        string calendarName = "Calendar")
    {
        var mailbox = _fake.Seed(owner, subject, subject);
        var now = _clock.GetUtcNow();
        var entry = new CalendarEvent("first", null, title, now.AddHours(1), now.AddHours(2), null, null, "busy", "accepted", false);
        _fake.SeedCalendars(mailbox, new ProviderCalendar(calendarId, calendarName, [entry]));
        return entry;
    }

    private ValueTask<IOpenTayOsUser> OpenUserAsync(Guid id) => _provider!.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(id));

    private static ICalendarPaneSource Calendars(ITayOsUser user) => user.Features.Get<ICalendarPaneSource>()!;

    private static Task<WorkItemProgress> QueueAsync(ITayOsUser user, string alias) =>
        user.Jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), "Today", "Refresh calendar", Kind: CalendarJobKinds.SyncCalendar, ConnectionAlias: alias));

    private async Task SyncAsync(ITayOsUser user, string alias)
    {
        await QueueAsync(user, alias);
        await RunNextAsync();
    }

    private async Task RunNextAsync()
    {
        var job = Assert.IsType<JobSnapshot>(await _systemJobs.ClaimAsync(default));
        await using var user = await OpenUserAsync(job.OwnerId);
        var jobServices = Services(user);
        var handler = Assert.Single(jobServices.GetServices<JobRegistration>(), registration => registration.Kind == job.Kind);
        JobOutcome outcome;
        try
        {
            outcome = await handler.RunAsync(jobServices.GetRequiredService<IJobHandlerResolver>(), job.Payload,
                new WorkerJobContext(job, user, handler.Connection, _systemJobs), default);
        }
        catch (JobFailureException ex)
        {
            // Release the lane, as JobWorker does, so later jobs can be claimed.
            Assert.True(await _systemJobs.FinishAsync(job, ex is JobReconnectException ? WorkItemStatus.Reconnect : WorkItemStatus.Failed,
                ex.Message, ex.ErrorCode, null, TimeSpan.Zero, default));
            throw;
        }
        Assert.True(await _systemJobs.FinishAsync(job, WorkItemStatus.Completed, outcome.Message, null, outcome.Result, TimeSpan.Zero, default));
    }

    public async Task DisposeAsync()
    {
        if (_users is not null)
            await _users.DisposeAsync();
        if (_provider is not null)
            await _provider.DisposeAsync();
        if (_database is not null)
            await _database.DisposeAsync();
    }

    private static IServiceProvider Services(ITayOsUser user) => ((IServiceScope)user).ServiceProvider;

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 3, 9, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
