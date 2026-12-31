using Microsoft.AspNetCore.Http.Features;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Encodings.Web;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Agents;
using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Weather;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Home;
using TayOs.Jobs;
using TayOs.Mail;
using TayOs.Provider.Google;
using TayOs.Models;
using TayOs.News;
using TayOs.Photos;
using TayOs.Pages;
using TayOs.Provider.OpenMeteo;
using TayOs.Provider.Rss;
using TayOs.Provider.Test;
using TayOs.Plugins;
using TayOs.Provider.Microsoft;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Services.News;
using TayOs.Tasks;
using TayOs.Testing.Fakes;
using TayOs.Tests.Infrastructure;
using TayOs.Today;
using Xunit;
using Weather = TayOs.Weather;
using static TayOs.Weather.WeatherModule;
using static TayOs.Weather.WeatherPlaceUserExtensions;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class ProviderStartupTests(PostgresFixture fixture)
{
    private const string TestScheme = "ProviderStartup";
    private const string OwnerHeader = "X-Test-Owner";
    private const string SampleProvider = "test-provider";
    private const string SampleAlias = "sample:test-provider";
    private const string TasksChoice = "tasks";
    private const string WeatherChoice = "weather";
    private const string NewsChoice = "news";
    private const string RssUrl = "https://feeds.example.test/news.xml";
    private const string SampleCalendarId = "sample-calendar";
    private const string SampleMessageId = "demo-checklist";

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DashboardPluginMigrationsShareEfServicesWithoutSharingModels()
    {
        // Arrange
        await using var app = DashboardHost.Build(NewBuilder("Host=unused;Database=unused;Username=unused"));
        using var scope = app.Services.CreateScope();
        var migrations = scope.ServiceProvider.GetServices<IDatabaseMigration>().ToArray();
        var modelSources = new HashSet<IModelSource>(ReferenceEqualityComparer.Instance);
        var pluginNames = new List<(string Migration, string[] Plugins)>();

        // Act
        foreach (var migration in migrations)
        {
            await using var context = await migration.CreateContextAsync(default);
            modelSources.Add(context.GetService<IModelSource>());
            pluginNames.Add((migration.Name, context.Model.GetEntityTypes().Select(entity => entity.PluginName())
                .OfType<string>().Distinct().ToArray()));
        }

        // Assert
        Assert.All(pluginNames, entry => Assert.Equal([entry.Migration], entry.Plugins));
        Assert.Single(modelSources);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HomeAssistantInConnectionsOffersExactlyTheThreeOptInReadAreas()
    {
        // Arrange
        await using var app = DashboardHost.Build(NewBuilder("Host=unused;Database=unused;Username=unused"));
        var providers = app.Services.GetRequiredService<AccountPaneProviders>();

        // Act
        var provider = providers.ById["homeassistant"];

        // Assert
        Assert.True(provider.RequireExplicitAccessSelection);
        Assert.Equal([CalendarAccountAccess.ReadId, HomeAccountAccess.ReadId, TasksAccountAccess.ReadId],
            provider.Areas.Select(area => area.Id).Order(StringComparer.Ordinal));
        Assert.All(provider.Areas, area => Assert.False(area.IncludesWriteAccess));
        Assert.DoesNotContain(provider.Areas, area => area.GrantOnly);
        Assert.True(provider.SupportsSetup(CalendarAccountAccess.Read));
        Assert.True(provider.SupportsSetup(TasksAccountAccess.Read));
        Assert.True(provider.SupportsSetup(HomeAccountAccess.Read));
        Assert.Collection(provider.CredentialFields!,
            address => Assert.Equal(AccountCredentialFieldKind.Address, address.Kind),
            token => Assert.Equal(AccountCredentialFieldKind.Secret, token.Kind));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ImmichInConnectionsOffersOnlyReadingPhotosWithAnAddressAndAPIKey()
    {
        // Arrange
        await using var app = DashboardHost.Build(NewBuilder("Host=unused;Database=unused;Username=unused"));
        var providers = app.Services.GetRequiredService<AccountPaneProviders>();

        // Act
        var provider = providers.ById["immich"];

        // Assert
        var area = Assert.Single(provider.Areas);
        Assert.Equal(PhotosAccountAccess.ReadId, area.Id);
        Assert.False(area.IncludesWriteAccess);
        Assert.Collection(provider.CredentialFields!,
            address => Assert.Equal(AccountCredentialFieldKind.Address, address.Kind),
            key => Assert.Equal(AccountCredentialFieldKind.Secret, key.Kind));
    }

    [PostgresFact]
    public async Task DashboardMigrationsBringAnEmptyDatabaseUpToDate()
    {
        // Arrange
        await using var database = await fixture.CreateEmptyAsync();
        await using var app = DashboardHost.Build(NewBuilder(database.ConnectionString));
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        var platform = services.GetRequiredService<IDbContextFactory<TayOsDbContext>>();
        var contributions = services.GetServices<IDatabaseMigration>().ToArray();

        // Act
        await app.Services.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(default);

        // Assert
        Assert.Equal([
            "agents", "ai", "caldav", "calendar", "github", "google", "home", "homeassistant", "ics", "immich", "jellyfin", "jobs", "mail", "microsoft",
            "mountains", "news", "photos", "rss", "tasks", "test_provider", "today", "traffic", "weather"
        ], contributions.Select(migration => migration.Name).Order(StringComparer.Ordinal));
        await using var platformContext = await platform.CreateDbContextAsync();
        await AssertMigrationsAppliedAsync(platformContext);
        await using var platformModel = new TayOsDbContextDesignFactory().CreateDbContext([]);
        Assert.False(platformModel.Database.HasPendingModelChanges());
        foreach (var contribution in contributions)
        {
            await using var context = await contribution.CreateContextAsync(default);
            await AssertMigrationsAppliedAsync(context);
            Assert.False(context.Database.HasPendingModelChanges(), $"{contribution.Name} has pending model changes.");
        }

        static async Task AssertMigrationsAppliedAsync(DbContext context)
        {
            var migrations = context.Database.GetMigrations().ToArray();
            Assert.NotEmpty(migrations);
            Assert.EndsWith("_InitialCreate", migrations[0], StringComparison.Ordinal);
            Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        }
    }

    [PostgresFact]
    public async Task UpgradingTheProviderBaselinesPreservesExistingGrantIdsAndDropsUnknownBits()
    {
        // Arrange
        await using var database = await fixture.CreateEmptyAsync();
        await using var app = DashboardHost.Build(NewBuilder(database.ConnectionString));
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await using var platform = await services.GetRequiredService<IDbContextFactory<TayOsDbContext>>().CreateDbContextAsync();
        await ApplyBaselineAsync(platform);
        var providers = services.GetServices<IDatabaseMigration>()
            .Where(migration => migration.Name is "caldav" or "google" or "ics" or "microsoft");
        foreach (var provider in providers)
        {
            await using var context = await provider.CreateContextAsync(default);
            await ApplyBaselineAsync(context);
        }
        var owner = Guid.NewGuid();
        var revision = Guid.NewGuid();
        await platform.Database.ExecuteSqlAsync($"""
            INSERT INTO public.owners ("Id", "CreatedAtUtc") VALUES ({owner}, now());
            INSERT INTO public.account_connections ("OwnerId", "Alias", "Provider", "CreatedAtUtc")
                VALUES ({owner}, 'g', 'google', now()), ({owner}, 'm', 'graph', now()),
                    ({owner}, 'c', 'caldav', now()), ({owner}, 'i', 'ics', now());
            INSERT INTO google.accounts ("OwnerId", "Alias", "ProviderAccountId", "Revision", "ProtectedTokens", "Access")
                VALUES ({owner}, 'g', 'google-subject', {revision}, decode('aa', 'hex'), 55 | (1 << 27));
            INSERT INTO microsoft.accounts ("OwnerId", "Alias", "ProviderAccountId", "Revision", "ProtectedTokens", "Access")
                VALUES ({owner}, 'm', 'microsoft-subject', {revision}, decode('bb', 'hex'), 63);
            INSERT INTO caldav.accounts ("OwnerId", "Alias", "ProviderAccountId", "Revision", "ProtectedCredential", "CredentialRejected", "Access")
                VALUES ({owner}, 'c', 'caldav-subject', {revision}, decode('cc', 'hex'), false, 18);
            INSERT INTO ics.accounts ("OwnerId", "Alias", "ProviderAccountId", "Revision", "ProtectedCredential", "CredentialRejected", "Access")
                VALUES ({owner}, 'i', 'ics-subject', {revision}, decode('dd', 'hex'), false, 1 << 27);
            """);

        // Act
        await app.Services.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(default);

        // Assert
        var query = services.GetRequiredService<IConnectedAccountState>().Query(platform).Where(account => account.OwnerId == owner);
        var rows = await query.ToDictionaryAsync(row => row.Alias);
        Assert.Equal(4, rows.Count);
        Assert.All(rows.Values, row => Assert.Equal(revision, row.Revision));
        Assert.Equal(["calendar.read", "mail.read", "mail.write", "tasks.read", "tasks.write"], rows["g"].Access.Ids.ToArray());
        Assert.Equal(["calendar.read", "calendar.write", "mail.read", "mail.write", "tasks.read", "tasks.write"], rows["m"].Access.Ids.ToArray());
        Assert.Equal(["calendar.read", "tasks.read"], rows["c"].Access.Ids.ToArray());
        Assert.True(rows["i"].Access.IsEmpty);
        Assert.Equal(["g", "m"], await query.Where(row => ConnectedAccountState.HasAccess(row.AccessIds, "mail.write"))
            .OrderBy(row => row.Alias).Select(row => row.Alias).ToArrayAsync());

        static Task ApplyBaselineAsync(DbContext context)
        {
            var script = context.GetService<IMigrator>().GenerateScript(toMigration: context.Database.GetMigrations().First());
            return context.Database.ExecuteSqlRawAsync(script);
        }
    }

    [PostgresFact]
    public async Task RefreshingSampleTasksPersistsAReadOnlySnapshotThatCanBeRestoredAfterRestart()
    {
        // Arrange
        await using var database = await fixture.CreateEmptyAsync();
        await using var app = await BuildMigratedAsync(NewBuilder(database.ConnectionString));
        var owner = await ResolveOwnerAsync(app, "alice");
        await using var alice = await OpenAsync(app, owner);
        var settings = FeatureSettings(alice);
        // The provider needs no separate opt-in; choosing sample data is its setup.
        var providers = await alice.Providers.ListAsync(default);
        var initialAccount = await alice.ReadAccountAsync(SampleAlias, default);
        var initialToday = await TodayAvailableAsync(app, alice);
        var initialChoices = await settings.ListAsync(default);
        var initialSnapshots = await alice.Tasks.Snapshots.ReadAsync(default);
        var initialQueueFailure = await Record.ExceptionAsync(() => QueueTasksAsync(alice));
        var beforeEnable = alice.ChangeToken;

        // Act
        await settings.SetEnabledAsync(TasksChoice, true, default);
        var notifiedOnEnable = beforeEnable.HasChanged;
        var enabledToday = await TodayAvailableAsync(app, alice);
        var accounts = await alice.ReadAccountsAsync(default);
        var read = accounts.Single().Features.Get<ITaskReadFeature>();
        var lists = read is null ? null : await read.ListListsAsync(default);
        var refresh = await QueueTasksAsync(alice);
        var ranRefresh = await Worker(app).ClaimAndRunAsync(default);
        var refreshResult = await alice.Jobs.GetByIdAsync(refresh.Id);
        var refreshedSnapshots = await alice.Tasks.Snapshots.ReadAsync(default);
        await settings.SetEnabledAsync(TasksChoice, false, default);

        await using var restarted = DashboardHost.Build(NewBuilder(database.ConnectionString));
        await using var resumed = await OpenAsync(restarted, owner);
        var resumedSettings = FeatureSettings(resumed);
        var resumedChoices = await resumedSettings.ListAsync(default);
        await resumedSettings.SetEnabledAsync(TasksChoice, true, default);
        var restoredSnapshots = await resumed.Tasks.Snapshots.ReadAsync(default);

        // Assert
        Assert.IsAssignableFrom<IIntegrationProviderFeatures>(settings);
        Assert.True(Assert.Single(providers, choice => choice.Provider.Id == SampleProvider).Enabled);
        Assert.Null(initialAccount);
        Assert.False(initialToday);
        Assert.False(Assert.Single(initialChoices, choice => choice.Id == TasksChoice).Enabled);
        Assert.Empty(initialSnapshots);
        Assert.IsType<InvalidOperationException>(initialQueueFailure);

        Assert.True(notifiedOnEnable);
        Assert.True(enabledToday);
        var account = Assert.Single(accounts);
        Assert.Equal(SampleAlias, account.Alias);
        Assert.Null(account.Features.Get<ITaskWriteFeature>());
        Assert.IsAssignableFrom<ITaskReadFeature>(read);
        Assert.Single(lists!);
        Assert.True(ranRefresh);
        Assert.Equal(WorkItemStatus.Completed, refreshResult?.Status);
        var snapshot = Assert.Single(refreshedSnapshots);
        Assert.Equal(TaskSourceStatus.Fresh, snapshot.Status);
        Assert.False(snapshot.HasWriteGrant);
        Assert.False(snapshot.CanArchive);
        Assert.False(snapshot.CanChangeAccess);
        var items = Assert.Single(snapshot.Lists).Items;
        Assert.Contains(items, item => !item.IsCompleted && item.Fields.Due is { } due && due is DateDue);
        Assert.Contains(items, item => !item.IsCompleted && item.Fields.Due is { } due && due is TimedDue);
        Assert.Contains(items, item => item.IsCompleted);

        Assert.IsAssignableFrom<IIntegrationProviderFeatures>(resumedSettings);
        Assert.False(Assert.Single(resumedChoices, choice => choice.Id == TasksChoice).Enabled);
        var restored = Assert.Single(restoredSnapshots);
        Assert.Equal(snapshot.Source, restored.Source);
        Assert.Equal(items.OrderBy(item => item.Key.TaskId), Assert.Single(restored.Lists).Items.OrderBy(item => item.Key.TaskId));
    }

    [PostgresTheory]
    [InlineData("disabled")]
    [InlineData("production")]
    [InlineData("other-owner")]
    public async Task SampleTasksStayHiddenAndCannotBeRefreshedOutsideTheirOwnerAndDevelopmentChoice(string boundary)
    {
        // Arrange
        var disabled = boundary == "disabled";
        var production = boundary == "production";
        var otherOwner = boundary == "other-owner";
        await using var database = await fixture.CreateEmptyAsync();
        await using var app = await BuildMigratedAsync(NewBuilder(database.ConnectionString));
        var owner = await ResolveOwnerAsync(app, "alice");
        await using var alice = await OpenAsync(app, owner);
        var settings = FeatureSettings(alice);
        await SaveSampleTasksAsync(app, alice);
        var read = (await alice.ReadAccountAsync(SampleAlias, default))!.Features.Get<ITaskReadFeature>()!;
        var list = (await read.ListListsAsync(default)).Single();
        var queued = otherOwner ? null : await QueueTasksAsync(alice);
        var beforeDisable = alice.ChangeToken;
        await using var productionApp = production ? BuildProduction(database.ConnectionString) : null;
        await using var separateUser = disabled ? null
            : await OpenAsync(productionApp ?? app, otherOwner ? await ResolveOwnerAsync(app, "bob") : owner);
        var user = separateUser ?? alice;

        // Act
        if (disabled)
            await settings.SetEnabledAsync(TasksChoice, false, default);
        var staleReadFailure = disabled ? await Record.ExceptionAsync(() => read.ListTasksAsync(list.Key, default)) : null;
        var notifiedOnDisable = beforeDisable.HasChanged;
        var today = disabled ? await TodayAvailableAsync(app, alice) : null;
        var providers = production ? await user.Providers.ListAsync(default) : [];
        var userSettings = user.Features.GetKeyed<IIntegrationProviderFeatures>(SampleProvider);
        var userChoices = otherOwner ? await userSettings!.ListAsync(default) : [];
        var snapshots = await user.Tasks.Snapshots.ReadAsync(default);
        var account = await user.ReadAccountAsync(SampleAlias, default);
        var queueFailure = await Record.ExceptionAsync(() => QueueTasksAsync(user));
        var ranQueued = queued is not null && await Worker(productionApp ?? app).ClaimAndRunAsync(default);
        var queuedResult = queued is null ? null : await user.Jobs.GetByIdAsync(queued.Id);
        var retry = queued is null ? null : await user.Jobs.RetryAsync(queued.Id);

        // Assert
        if (production)
        {
            Assert.DoesNotContain(providers, choice => choice.Provider.Id == SampleProvider);
            Assert.Null(userSettings);
        }
        else if (disabled)
        {
            Assert.Equal(AccountProviderFailure.NotFound, Assert.IsType<AccountProviderException>(staleReadFailure).Failure);
            Assert.True(notifiedOnDisable);
            Assert.False(today);
        }
        else
        {
            Assert.IsAssignableFrom<IIntegrationProviderFeatures>(userSettings);
            Assert.False(Assert.Single(userChoices, choice => choice.Id == TasksChoice).Enabled);
        }
        Assert.Empty(snapshots);
        Assert.Null(account);
        Assert.IsType<InvalidOperationException>(queueFailure);
        if (!otherOwner)
        {
            Assert.True(ranQueued);
            var failure = Assert.IsType<WorkItemProgress>(queuedResult);
            Assert.Equal((WorkItemStatus.Failed, "tasks_unavailable"), (failure.Status, failure.ErrorCode));
            Assert.Null(retry);
        }
    }

    private static async Task SaveSampleTasksAsync(WebApplication app, ITayOsUser user)
    {
        await FeatureSettings(user).SetEnabledAsync(TasksChoice, true, default);
        await SeedRefreshAsync(app, user, await QueueTasksAsync(user), default);
    }

    private static async Task<bool?> TodayAvailableAsync(WebApplication app, ITayOsUser user)
    {
        using var scope = app.Services.CreateScope();
        var requirement = scope.ServiceProvider.GetServices<IPaneView>().OfType<TodayPaneView>().Single().Visibility.Requirement!;
        return await requirement.ReadAsync(user, scope.ServiceProvider.GetRequiredService<IPaneFailures>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
    }

    private static async Task<WebApplication> BuildMigratedAsync(WebApplicationBuilder builder, CancellationToken ct = default)
    {
        var app = DashboardHost.Build(builder);
        try
        {
            await app.Services.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(ct);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private static Task<Guid> ResolveOwnerAsync(WebApplication app, string subject, CancellationToken ct = default) =>
        app.Services.GetRequiredService<AppUserStore>().ResolveAsync("https://issuer.example.test", subject, null, ct);
    private static ValueTask<IOpenTayOsUser> OpenAsync(WebApplication app, Guid owner) =>
        app.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(owner));
    private static JobWorker Worker(WebApplication app) =>
        app.Services.GetServices<IHostedService>().OfType<JobWorker>().Single();
    private static IIntegrationProviderFeatures FeatureSettings(ITayOsUser user) =>
        user.Features.GetKeyed<IIntegrationProviderFeatures>(SampleProvider)!;
    private static Task<WorkItemProgress> QueueTasksAsync(ITayOsUser user) =>
        user.Jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), "Tasks", "Refresh", Kind: TaskJobKinds.Refresh, ConnectionAlias: SampleAlias));

    [Fact]
    [Trait("Category", "Unit")]
    public void InboxMappingSkipsMailboxesWithoutMailAndLabelsUnknownProviders()
    {
        // Arrange
        var accounts = new ConnectedAccountSettings([], _ => null);
        var mailbox = new InboxMailboxView("unknown:mail", "unknown-provider", "Unknown mailbox",
            InboxSyncStatus.NeverSynced, null, null, null, false);
        var noMail = new InboxMailboxView("unknown:tasks", "unknown-provider", "Tasks only",
            InboxSyncStatus.NeverSynced, null, null, null, false) { CanReadMail = false };

        // Act
        var mailboxes = InboxPaneMapping.ToPaneMailboxes([mailbox, noMail], accounts);

        // Assert
        Assert.Equal("unknown-provider", Assert.Single(mailboxes).ProviderLabel);
    }

    [PostgresFact]
    public async Task EnablingSampleMailAddsAReadOnlyMailboxWithSavedMessagesAndClassifications()
    {
        // Arrange
        await using var database = await fixture.CreateEmptyAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        await using var app = await BuildMailCalendarHostAsync(database.ConnectionString, clock, ct);
        var seed = await SeedSyncAccountAsync(app, clock, ct);
        var real = seed.Alias!;
        await using var alice = await app.Services.OpenUserAsync(seed.Owner, ct);
        var settings = FeatureSettings(alice);
        var today = alice.Features.Get<ITodayPaneInbox>()!;
        var paneInbox = alice.Features.Get<IMailPaneInbox>()!;
        var paneQuery = new PaneInboxQuery(null, null, false, PaneInboxSort.Newest, new Dictionary<PaneInboxGroup, int>());
        var initialChoices = await settings.ListAsync(ct);
        await SeedRefreshAsync(app, alice, real, MailJobKinds.SyncInbox, ct);
        await settings.SetEnabledAsync(TasksChoice, true, ct);
        var tasksAccess = (await alice.ReadAccountAsync(SampleAlias, ct))?.Access;
        var tasksToday = await today.GetTodayAsync(ct);
        var tasksInbox = await paneInbox.GetOverviewAsync(paneQuery, ct);
        await settings.SetEnabledAsync(TasksChoice, false, ct);

        // Act
        await settings.SetEnabledAsync("mail", true, ct);
        var mailToday = await today.GetTodayAsync(ct);
        var mailInbox = await paneInbox.GetOverviewAsync(paneQuery, ct);
        var mailAccount = (await alice.ReadAccountAsync(SampleAlias, ct))!;
        var refresh = await RunSyncAsync(app, alice, await QueueSyncAsync(alice, SampleAlias, MailJobKinds.SyncInbox, ct), ct);
        var inbox = await alice.Mail.Inbox.GetOverviewAsync(new(), ct);
        var selected = await alice.Mail.Inbox.GetMessageAsync(SampleAlias, SampleMessageId, ct);
        var content = await alice.Mail.Content.ReadMessageAsync(SampleAlias, SampleMessageId, ct);
        await alice.Mail.Classifications.SaveAsync(null, [new(content!.Id, content.Subject, MailCategory.Read, "Sample reason.")], ct);
        var liveInbox = await alice.Mail.Inbox.GetTodayAsync(ct);
        var bodies = mailAccount.Features.Get<IMessageBodyFeature>()!;
        var body = await bodies.ReadBodyAsync(SampleMessageId, _ => Task.CompletedTask, ct);
        var jobs = await alice.Jobs.GetAllAsync(ct);

        // Assert
        Assert.IsType<string>(real);
        Assert.IsAssignableFrom<IIntegrationProviderFeatures>(settings);
        Assert.All(initialChoices, choice => Assert.False(choice.Enabled));
        Assert.IsAssignableFrom<ITodayPaneInbox>(today);
        Assert.IsAssignableFrom<IMailPaneInbox>(paneInbox);
        Assert.Equal(TasksAccountAccess.Read, tasksAccess);
        Assert.Equal([real], tasksToday.Mailboxes.Select(mailbox => mailbox.Alias));
        Assert.Equal([real], tasksInbox.Mailboxes.Select(mailbox => mailbox.Alias));
        Assert.Equal((SampleAlias, "Test provider"), mailToday.Mailboxes
            .Where(mailbox => mailbox.Alias == SampleAlias).Select(mailbox => (mailbox.Alias, mailbox.ProviderLabel)).Single());
        Assert.Equal((SampleAlias, "Test provider"), mailInbox.Mailboxes
            .Where(mailbox => mailbox.Alias == SampleAlias).Select(mailbox => (mailbox.Alias, mailbox.ProviderLabel)).Single());
        Assert.IsAssignableFrom<IConnectedAccount>(mailAccount);
        Assert.Equal(MailAccountAccess.Read, mailAccount.Access);
        Assert.Null(mailAccount.Features.Get<IMailMoveFeature>());
        Assert.IsAssignableFrom<IInboxChangesFeature>(mailAccount.Features.Get<IInboxChangesFeature>());
        AssertSyncResult(refresh, WorkItemStatus.Completed);
        Assert.True(SampleMessageIds(inbox).Length > 1);
        Assert.Contains(inbox.Inbox.Messages, message => message.MailboxAlias == real && message.Subject == SyncProvider.Subject);
        Assert.StartsWith("Sample:", Assert.IsType<InboxMessageView>(selected).Subject, StringComparison.Ordinal);
        Assert.Contains("dashboard", Assert.IsType<MailContent>(content).Body);
        Assert.Contains(liveInbox.NeedsYou.Messages, message => message.MailboxAlias == SampleAlias && message.MessageId == SampleMessageId);
        Assert.IsAssignableFrom<IMessageBodyFeature>(bodies);
        Assert.Contains("Open Mail", body.Body);
        Assert.DoesNotContain(jobs, job => job.ConnectionAlias == SampleAlias && job.Kind == MailJobKinds.EmbedMessages);
    }

    [PostgresFact]
    public async Task RefreshingSampleCalendarAddsAgendaEventsButKeepsSamplesOutOfThePaper()
    {
        // Arrange
        await using var database = await fixture.CreateEmptyAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        await using var app = await BuildMailCalendarHostAsync(database.ConnectionString, clock, ct);
        var seed = await SeedSyncAccountAsync(app, clock, ct);
        var real = seed.Alias!;
        await using var alice = await app.Services.OpenUserAsync(seed.Owner, ct);
        var settings = FeatureSettings(alice);
        await SeedRefreshAsync(app, alice, real, CalendarJobKinds.SyncCalendar, ct);
        var excluded = await alice.CalendarAgenda.SetIncludedAsync(real, "primary", included: false, ct);
        await settings.SetEnabledAsync("mail", true, ct);
        await SeedRefreshAsync(app, alice, SampleAlias, MailJobKinds.SyncInbox, ct);
        var beforeCalendar = await ReadSampleCalendarAsync(alice, ct);

        // Act
        await settings.SetEnabledAsync("calendar", true, ct);
        var both = (await alice.ReadAccountAsync(SampleAlias, ct))!;
        var refresh = await RunSyncAsync(app, alice, await QueueSyncAsync(alice, SampleAlias, CalendarJobKinds.SyncCalendar, ct), ct);
        var calendarSelection = await ReadSampleCalendarAsync(alice, ct);
        var agenda = await alice.CalendarAgenda.ReadAsync(ct);
        var agendaDay = CalendarAgenda.Create(agenda.Select(account => account.Included), clock.GetUtcNow(), TimeZoneInfo.Utc).Days[0];
        var paper = await alice.ServiceProvider.GetRequiredService<ITodayPaperSource>().ReadAsync(alice, TimeZoneInfo.Utc, null, ct);

        // Assert
        Assert.True(excluded);
        Assert.Null(beforeCalendar);
        AssertSyncResult(refresh, WorkItemStatus.Completed);
        Assert.IsAssignableFrom<IConnectedAccount>(both);
        Assert.Equal(MailAccountAccess.Read | CalendarAccountAccess.Read, both.Access);
        Assert.Null(both.Features.Get<ICalendarWriteFeature>());
        Assert.IsAssignableFrom<ICalendarReadFeature>(both.Features.Get<ICalendarReadFeature>());
        var sampleCalendar = Assert.IsType<CalendarReadSelection>(calendarSelection).Calendar;
        Assert.Equal("Sample Calendar", sampleCalendar.Name);
        Assert.Contains(sampleCalendar.Events, entry => entry.AllDayStart is null && entry.Start > clock.GetUtcNow());
        Assert.Contains(sampleCalendar.Events, entry => entry.AllDayStart is not null);
        Assert.Contains("primary", Assert.Single(agenda, account => account.Id == real).Excluded);
        Assert.Contains(agendaDay.Events, entry => entry.Id == "sample-demo-day");
        Assert.Empty(paper.Sections.Single(section => section.Descriptor.Id == "agenda").Content.Items);
        Assert.DoesNotContain(paper.Sections.Single(section => section.Descriptor.Id == "mail").Content.Items.OfType<PaperCorrespondence>(),
            item => item.Facts.MailboxAlias == SampleAlias);
    }

    [PostgresTheory]
    [InlineData("mail", WorkItemStatus.Failed)]
    [InlineData("calendar", WorkItemStatus.Reconnect)]
    public async Task DisablingOneSampleChoiceFencesItsQueuedSyncWithoutHidingTheOther(string choice, WorkItemStatus expected)
    {
        // Arrange
        var mail = choice == "mail";
        var kind = mail ? MailJobKinds.SyncInbox : CalendarJobKinds.SyncCalendar;
        await using var database = await fixture.CreateEmptyAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        await using var app = await BuildMailCalendarHostAsync(database.ConnectionString, clock, ct);
        var seed = await SeedSyncAccountAsync(app, clock, ct);
        await using var alice = await app.Services.OpenUserAsync(seed.Owner, ct);
        if (mail)
            await SeedRefreshAsync(app, alice, seed.Alias!, MailJobKinds.SyncInbox, ct);
        await SeedSampleMailAndCalendarAsync(app, alice, ct);
        var settings = FeatureSettings(alice);
        var initialIds = await ReadSampleMessageIdsAsync(alice, ct);
        var initialCalendar = await ReadSampleCalendarAsync(alice, ct);
        var stale = (await alice.ReadAccountAsync(SampleAlias, ct))!.Features;
        var staleMail = stale.Get<IInboxChangesFeature>()!;
        var staleCalendar = stale.Get<ICalendarReadFeature>()!;
        var pending = await QueueSyncAsync(alice, SampleAlias, kind, ct);

        // Act
        await settings.SetEnabledAsync(choice, false, ct);
        var ids = await ReadSampleMessageIdsAsync(alice, ct);
        var message = await ReadSampleMessageAsync(alice, ct);
        var calendar = await ReadSampleCalendarAsync(alice, ct);
        var realMessage = mail ? await alice.Mail.Inbox.GetMessageAsync(seed.Alias!, "message-1", ct) : null;
        var error = mail
            ? await Record.ExceptionAsync(() => staleMail.ReadChangesAsync(null, false, ct))
            : await Record.ExceptionAsync(() => staleCalendar.ReadCalendarsAsync(clock.GetUtcNow(), clock.GetUtcNow().AddDays(1), ct));
        var denied = await RunSyncAsync(app, alice, pending, ct);
        await settings.SetEnabledAsync(choice, true, ct);
        var restored = await RunSyncAsync(app, alice, await QueueSyncAsync(alice, SampleAlias, kind, ct), ct);
        var restoredIds = await ReadSampleMessageIdsAsync(alice, ct);
        var restoredCalendar = await ReadSampleCalendarAsync(alice, ct);
        var accounts = await alice.ReadAccountsAsync(ct);
        var jobs = await alice.Jobs.GetAllAsync(ct);
        var choices = await settings.ListAsync(ct);

        // Assert
        if (mail)
        {
            Assert.Empty(ids);
            Assert.Null(message);
            Assert.NotNull(realMessage);
            Assert.NotNull(calendar);
        }
        else
        {
            Assert.Null(calendar);
            Assert.NotNull(message);
        }
        Assert.Equal(AccountProviderFailure.NotFound, Assert.IsType<AccountProviderException>(error).Failure);
        AssertSyncResult(denied, expected);
        AssertSyncResult(restored, WorkItemStatus.Completed);
        Assert.Equal(initialIds, restoredIds);
        Assert.Equal(initialCalendar!.Calendar.Events.Select(entry => entry.Id), restoredCalendar!.Calendar.Events.Select(entry => entry.Id));
        Assert.Single(accounts, account => account.Alias == SampleAlias);
        Assert.DoesNotContain(jobs, job => job.ConnectionAlias == SampleAlias && job.Kind == MailJobKinds.EmbedMessages);
        Assert.False(Assert.Single(choices, item => item.Id == TasksChoice).Enabled);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedSampleMailAndCalendarStayHiddenFromOtherOwnersAndProduction(bool production)
    {
        // Arrange
        await using var database = await fixture.CreateEmptyAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        await using var app = await BuildMailCalendarHostAsync(database.ConnectionString, clock, ct);
        var owner = await ResolveOwnerAsync(app, "alice", ct);
        await using var alice = await OpenAsync(app, owner);
        await SeedSampleMailAndCalendarAsync(app, alice, ct);
        var savedIds = await ReadSampleMessageIdsAsync(alice, ct);
        await using var productionApp = production ? BuildProduction(database.ConnectionString) : null;
        var reader = production ? owner : await ResolveOwnerAsync(app, "bob", ct);
        await using var user = await OpenAsync(productionApp ?? app, reader);

        // Act
        var hiddenIds = await ReadSampleMessageIdsAsync(user, ct);
        var hiddenCalendar = await ReadSampleCalendarAsync(user, ct);
        var hiddenAccount = await user.ReadAccountAsync(SampleAlias, ct);
        var hiddenMail = await ReadSampleMessageAsync(user, ct);
        var aliceIds = await ReadSampleMessageIdsAsync(alice, ct);
        var aliceCalendar = await ReadSampleCalendarAsync(alice, ct);

        // Assert
        Assert.Empty(hiddenIds);
        Assert.Null(hiddenCalendar);
        Assert.Null(hiddenAccount);
        Assert.Null(hiddenMail);
        Assert.NotEmpty(savedIds);
        Assert.Equal(savedIds, aliceIds);
        Assert.NotNull(aliceCalendar);
    }

    private static Task<WebApplication> BuildMailCalendarHostAsync(string connectionString, FakeTimeProvider clock, CancellationToken ct)
    {
        var builder = NewBuilder(connectionString, new() { ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://dashboard.example.test" });
        builder.Services.AddSingleton<TimeProvider>(clock);
        var embeddings = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embeddings.GetService(typeof(EmbeddingGeneratorMetadata)).Returns(new EmbeddingGeneratorMetadata(
            "test", default, "test-model", 1536));
        builder.Services.AddSingleton(embeddings);
        RegisterSyncProvider(builder.TayOs);
        return BuildMigratedAsync(builder, ct);
    }

    private static async Task<SeedBeforeWorkers> SeedSyncAccountAsync(WebApplication app, TimeProvider clock, CancellationToken ct)
    {
        var seed = new SeedBeforeWorkers(app.Services, provider: true, clock);
        await seed.StartAsync(ct);
        return seed;
    }

    private static async Task SeedSampleMailAndCalendarAsync(WebApplication app, ITayOsUser user, CancellationToken ct)
    {
        var settings = FeatureSettings(user);
        await settings.SetEnabledAsync("mail", true, ct);
        await settings.SetEnabledAsync("calendar", true, ct);
        await SeedRefreshAsync(app, user, SampleAlias, MailJobKinds.SyncInbox, ct);
        await SeedRefreshAsync(app, user, SampleAlias, CalendarJobKinds.SyncCalendar, ct);
    }

    private static Task<WorkItemProgress> QueueSyncAsync(ITayOsUser user, string connection, JobKind kind, CancellationToken ct) =>
        user.Jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), "dashboard", "Refresh", Kind: kind, ConnectionAlias: connection), ct);

    private static async Task<(bool Ran, WorkItemProgress? Progress)> RunSyncAsync(
        WebApplication app, ITayOsUser user, WorkItemProgress job, CancellationToken ct)
    {
        var ran = await Worker(app).ClaimAndRunAsync(ct);
        return (ran, await user.Jobs.GetByIdAsync(job.Id, ct));
    }

    private static async Task SeedRefreshAsync(WebApplication app, ITayOsUser user, string alias, JobKind kind, CancellationToken ct) =>
        await SeedRefreshAsync(app, user, await QueueSyncAsync(user, alias, kind, ct), ct);

    private static async Task SeedRefreshAsync(WebApplication app, ITayOsUser user, WorkItemProgress queued, CancellationToken ct)
    {
        var (ran, progress) = await RunSyncAsync(app, user, queued, ct);
        if (!ran || progress?.Status != WorkItemStatus.Completed)
            throw new InvalidOperationException($"{queued.Kind}: seed refresh did not complete ({progress?.ErrorCode}).");
    }

    private static void AssertSyncResult((bool Ran, WorkItemProgress? Progress) result, WorkItemStatus expected)
    {
        Assert.True(result.Ran);
        var progress = Assert.IsType<WorkItemProgress>(result.Progress);
        Assert.True(progress.Status == expected, $"{progress.Kind}: expected {expected}, got {progress.Status} ({progress.ErrorCode}).");
    }

    private static string[] SampleMessageIds(InboxOverview overview) =>
        [.. overview.Inbox.Messages.Where(message => message.MailboxAlias == SampleAlias).Select(message => message.MessageId).Order()];
    private static async Task<string[]> ReadSampleMessageIdsAsync(ITayOsUser user, CancellationToken ct) =>
        SampleMessageIds(await user.Mail.Inbox.GetOverviewAsync(new(), ct));
    private static Task<CalendarReadSelection?> ReadSampleCalendarAsync(ITayOsUser user, CancellationToken ct) =>
        user.CalendarAgenda.ReadIncludedCalendarAsync(SampleAlias, SampleCalendarId, ct);
    private static Task<InboxMessageView?> ReadSampleMessageAsync(ITayOsUser user, CancellationToken ct) =>
        user.Mail.Inbox.GetMessageAsync(SampleAlias, SampleMessageId, ct);

    internal static void RegisterSyncProvider(ITayOsBuilder tayOs)
    {
        var kind = SyncProvider.ProviderKind;
        SyntheticAccountModel.Register(tayOs);
        tayOs.AddAccountProvider<SyncProvider, SyntheticAccountRow>(kind, _ => AccountProviderConfiguration.Valid(new(
                kind, SyncProvider.ClientId, "synthetic", "https://provider.example.test/authorize",
                "https://provider.example.test/token", "https://provider.example.test/userinfo", ["openid"], new Dictionary<string, string>())))
            .AddAccountScopes(kind.Id, MailAccountAccess.ReadId, ["mail.read"], typeof(IInboxChangesFeature))
            .AddAccountScopes(kind.Id, CalendarAccountAccess.ReadId, ["calendar.read"], typeof(ICalendarReadFeature))
            .AddFeatureProvider<IAccountFeatureContext, SyncProvider>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task SampleWeatherAppearsBesideTheSavedDefaultWithoutChangingItsForecast(bool liveWeatherEnabled)
    {
        // Arrange
        var requests = 0;
        var clock = SampleWeatherClock();
        await using var test = BuildWeatherUnitHost(clock, liveWeatherEnabled,
            () => Interlocked.Increment(ref requests));
        var alice = await OpenWeatherUnitUserAsync(test);
        var inputs = alice.Features.Get<IWeatherPaneInputs>()!;
        var settingsInputs = alice.Features.Get<IWeatherSettingsInputs>()!;
        var settings = FeatureSettings(alice);
        var real = SavedWeatherLocation();
        var initialChoices = await settings.ListAsync(default);
        var saved = await alice.SavedWeatherPlaces.SaveAsync(real, default);
        var defaultSet = await alice.SavedWeatherPlaces.SetDefaultAsync(real.Id, default);
        var unitSet = await alice.SavedWeatherPlaces.SetUnitAsync(Weather.TemperatureUnit.Fahrenheit, default);
        var initialPlaces = await inputs.ListAsync(default);
        var realHost = (await alice.WeatherPlaces.GetAsync(real.Id, default))!;
        // A server that doesn't allow Open-Meteo gives real places no forecast to read.
        var realForecast = realHost.Features.Get<Weather.IForecastFeature>();

        // Act
        await settings.SetEnabledAsync(WeatherChoice, true, default);
        var places = await inputs.ListAsync(default);
        var sample = places[1].Location;
        var settingsPlaces = await settingsInputs.ListAsync(default);
        var unit = await inputs.ReadUnitAsync(default);
        var enabledRealForecast = (await alice.WeatherPlaces.GetAsync(real.Id, default))!.Features.Get<Weather.IForecastFeature>();
        var host = (await alice.WeatherPlaces.GetAsync(sample.Id, default))!;
        var forecast = host.Features.Get<Weather.IForecastFeature>()!;
        var latest = host.Features.Get<Weather.ILatestWeatherFeature>()!;

        // Assert
        Assert.IsAssignableFrom<IWeatherPaneInputs>(inputs);
        Assert.IsAssignableFrom<IWeatherSettingsInputs>(settingsInputs);
        Assert.IsAssignableFrom<IIntegrationProviderFeatures>(settings);
        Assert.False(Assert.Single(initialChoices, choice => choice.Id == WeatherChoice).Enabled);
        Assert.Equal(Weather.SaveWeatherPlaceResult.SavedAsDefault, saved);
        Assert.True(defaultSet);
        Assert.True(unitSet);
        Assert.Equal(real.Id, Assert.Single(initialPlaces).Location.Id);
        Assert.IsAssignableFrom<Weather.IWeatherPlace>(realHost);
        Assert.Equal(liveWeatherEnabled, realForecast is not null);
        Assert.Collection(places, place => Assert.True(place.IsDefault), place => Assert.False(place.IsDefault));
        Assert.Equal("Sample Weather Place", sample.City);
        Assert.Equal(real.Id, Assert.Single(settingsPlaces).Location.Id);
        Assert.Equal(TemperatureUnit.Fahrenheit, unit);
        Assert.Same(realForecast, enabledRealForecast);
        Assert.IsAssignableFrom<Weather.IWeatherPlace>(host);
        Assert.IsAssignableFrom<Weather.IForecastFeature>(forecast);
        Assert.IsAssignableFrom<Weather.ILatestWeatherFeature>(latest);
        Assert.Equal(0, requests);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SampleWeatherReportsSeattleDaylightWithoutCallingAnExternalProvider()
    {
        // Arrange
        var clock = SampleWeatherClock();
        var requests = 0;
        await using var test = BuildWeatherUnitHost(clock, true, () => Interlocked.Increment(ref requests));
        var user = await OpenWeatherUnitUserAsync(test);
        var inputs = user.Features.Get<IWeatherPaneInputs>()!;
        await FeatureSettings(user).SetEnabledAsync(WeatherChoice, true, default);
        var sample = (await inputs.ListAsync(default)).Single().Location;
        var host = (await user.WeatherPlaces.GetAsync(sample.Id, default))!;

        // Act
        var report = await inputs.ReadWeatherAsync(sample, default);
        var radar = await inputs.ReadRadarAsync(sample, default);
        var alerts = await inputs.ReadAlertsAsync(sample, default);
        var latest = await inputs.ReadLatestAsync(sample, default);

        // Assert
        Assert.Null(host.Features.Get<Weather.IRadarFeature>());
        Assert.Null(host.Features.Get<Weather.IAlertFeature>());
        Assert.Equal(clock.GetUtcNow(), report.RetrievedAt);
        Assert.Equal(clock.GetUtcNow().AddMinutes(-30), report.Current!.ModelTime);
        Assert.Equal(report.Current.ModelTime.AddHours(23), report.Forecast!.Hours.Last().Time);
        Assert.Equal(new DateOnly(2026, 12, 25), report.Forecast.Days.First().Date);
        Assert.Equal(new DateOnly(2026, 12, 31), report.Forecast.Days.Last().Date);
        Assert.Equal(TimeSpan.FromHours(-8), report.Forecast.TimeZone.GetUtcOffset(report.RetrievedAt));
        Assert.Equal(new DateTimeOffset(2026, 12, 25, 7, 50, 0, TimeSpan.FromHours(-8)), report.Forecast.Days[0].Sunrise);
        // 15:00, 16:00 and 17:00 in Seattle, against the day's 16:20 sunset.
        Assert.Equal([true, true, false], report.Forecast.Hours.Take(3).Select(hour => hour.IsDay));
        Assert.True(report.Current.IsDay);
        Assert.Equal(RadarCoverage.NotCovered, radar.Coverage);
        Assert.Equal(AlertCoverage.NotCovered, alerts.Coverage);
        Assert.Equal(report.RetrievedAt, latest.Weather!.RetrievedAt);
        Assert.Equal(0, requests);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TurningOffSampleWeatherInvalidatesOldReadingsAndReenablingRestoresTheSamePlace()
    {
        // Arrange
        var requests = 0;
        var clock = SampleWeatherClock();
        await using var test = BuildWeatherUnitHost(clock, false, () => Interlocked.Increment(ref requests));
        var alice = await OpenWeatherUnitUserAsync(test);
        var inputs = alice.Features.Get<IWeatherPaneInputs>()!;
        var settings = FeatureSettings(alice);
        var real = SavedWeatherLocation();
        await alice.SavedWeatherPlaces.SaveAsync(real, default);
        await settings.SetEnabledAsync(WeatherChoice, true, default);
        var sample = (await inputs.ListAsync(default)).Single(place => !place.IsDefault).Location;
        var host = (await alice.WeatherPlaces.GetAsync(sample.Id, default))!;
        var forecast = host.Features.Get<Weather.IForecastFeature>()!;
        var latest = host.Features.Get<Weather.ILatestWeatherFeature>()!;
        await inputs.ReadWeatherAsync(sample, default);

        // Act
        await settings.SetEnabledAsync(WeatherChoice, false, default);
        var staleLatest = latest.Read();
        var staleForecast = await Record.ExceptionAsync(() => forecast.ReadWeatherAsync(default));
        var disabledPlace = await alice.WeatherPlaces.GetAsync(sample.Id, default);
        var disabledLatest = await inputs.ReadLatestAsync(sample, default);
        var disabledPlaces = await inputs.ListAsync(default);
        await settings.SetEnabledAsync(WeatherChoice, true, default);
        var restoredPlaces = await inputs.ListAsync(default);
        var finalChoices = await settings.ListAsync(default);
        var finalPlaces = await inputs.ListAsync(default);
        clock.Advance(TimeSpan.FromHours(1));
        var refreshedReport = await inputs.ReadWeatherAsync(sample, default);

        // Assert
        Assert.Equal(Weather.LatestWeather.None, staleLatest);
        Assert.IsType<Weather.WeatherUnavailableException>(staleForecast);
        Assert.Null(disabledPlace);
        Assert.Equal(PlaceReadings.None, disabledLatest);
        Assert.Equal(real.Id, Assert.Single(disabledPlaces).Location.Id);
        Assert.Equal(sample.Id, Assert.Single(restoredPlaces, place => !place.IsDefault).Location.Id);
        Assert.True(Assert.Single(finalChoices, choice => choice.Id == WeatherChoice).Enabled);
        Assert.Equal(sample.Id, Assert.Single(finalPlaces, place => !place.IsDefault).Location.Id);
        Assert.Equal(clock.GetUtcNow(), refreshedReport.RetrievedAt);
        Assert.Equal(0, requests);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoredSampleWeatherChoiceDoesNotLeakToAnotherOwnerOrProduction(bool production)
    {
        // Arrange
        var requests = 0;
        var clock = SampleWeatherClock();
        await using var database = await fixture.CreateEmptyAsync();
        var builder = NewBuilder(database.ConnectionString);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.ConfigureHttpClientDefaults(client => client.AddHttpMessageHandler(
            () => new RejectOutboundWeather(() => Interlocked.Increment(ref requests))));
        await using var app = await BuildMigratedAsync(builder);
        var owner = await ResolveOwnerAsync(app, "alice");
        await using var alice = await OpenAsync(app, owner);
        var real = SavedWeatherLocation();
        await alice.SavedWeatherPlaces.SaveAsync(real, default);
        await FeatureSettings(alice).SetEnabledAsync(WeatherChoice, true, default);
        var sample = (await alice.WeatherPlaces.ListAsync(default)).Single(place => place.Id != real.Id);
        await using var productionApp = production ? BuildProduction(database.ConnectionString) : null;
        var reader = production ? owner : await ResolveOwnerAsync(app, "bob");
        await using var user = await OpenAsync(productionApp ?? app, reader);

        // Act
        var hiddenPlace = await user.WeatherPlaces.GetAsync(sample.Id, default);
        var places = await user.WeatherPlaces.ListAsync(default);

        // Assert
        Assert.Null(hiddenPlace);
        if (production)
        {
            Assert.Null(user.Features.GetKeyed<IIntegrationProviderFeatures>(SampleProvider));
            Assert.Equal(real.Id, Assert.Single(places).Id);
        }
        else
        {
            Assert.Empty(places);
        }
        Assert.Equal(0, requests);
    }

    private static FakeTimeProvider SampleWeatherClock() => new(new DateTimeOffset(2026, 12, 25, 23, 30, 0, TimeSpan.Zero));
    private static Weather.WeatherLocation SavedWeatherLocation() => new(1, "Portland", "Oregon", "United States", 45.52, -122.68);

    private static TayOsTestHost BuildWeatherUnitHost(FakeTimeProvider clock, bool liveWeatherEnabled, Action onRequest)
    {
        var providers = Substitute.For<IUserProviders>();
        providers.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        return new TayOsTestHost().With(providers).Configure(tayOs =>
        {
            tayOs.Builder.Environment.EnvironmentName = Environments.Development;
            tayOs.Builder.Configuration["Weather:AllowNonCommercialOpenMeteo"] = liveWeatherEnabled ? "true" : "false";
            tayOs.Builder.Services.AddSingleton<TimeProvider>(clock);
            tayOs.Builder.Services.AddSingleton(Substitute.For<IPaneFailures>());
            tayOs.Builder.Services.ConfigureHttpClientDefaults(client => client.AddHttpMessageHandler(
                () => new RejectOutboundWeather(onRequest)));
            tayOs.AddOpenMeteo().AddTestProvider().AddWeather();
        });
    }

    private static async Task<ITayOsUser> OpenWeatherUnitUserAsync(TayOsTestHost test)
    {
        var owner = Guid.NewGuid();
        var data = new WeatherTestData(owner, test.Services.GetServices<IDbModelBuilderPlugin>());
        var user = await test.OpenUserAsync(owner, features => features.Set<IUserData>(data));
        WeatherPaneSource.Attach(user, user.Services);
        return user;
    }

    private sealed class WeatherTestData(Guid owner, IEnumerable<IDbModelBuilderPlugin> plugins) : IUserData
    {
        private readonly DbContextOptions<TayOsDbContext> _options = new DbContextOptionsBuilder<TayOsDbContext>()
            .UseInMemoryDatabase($"sample-weather-{Guid.NewGuid():N}")
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .UseModelPlugins(plugins)
            .Options;
        private readonly IPlatformDatabaseOperations _operations = Substitute.For<IPlatformDatabaseOperations>();

        public Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var db = new TayOsDbContext(_options, _operations);
            db.SetOwner(owner);
            return Task.FromResult<TayOsDbContextBase>(db);
        }
    }

    private sealed class RejectOutboundWeather(Action onRequest) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onRequest();
            throw new InvalidOperationException("Sample Weather must not send an HTTP request.");
        }
    }

    [PostgresFact]
    public async Task RefreshingSampleNewsSavesExcerptsAndReenablingDoesNotDuplicateThem()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = timeout.Token;
        await using var database = await fixture.CreateEmptyAsync();
        var transport = new UnexpectedNewsHttp();
        var chat = Substitute.For<IChatClient>();
        await using var app = await BuildNewsHostAsync(database.ConnectionString, transport, chat, ct);
        var owner = await ResolveOwnerAsync(app, "alice", ct);
        var rss = await SeedPausedFeedAsync(database, owner, ct);
        await using var alice = await OpenAsync(app, owner);
        var settings = FeatureSettings(alice);
        var news = alice.News.Subscriptions;
        var initialFeeds = await news.ListAsync(ct);
        var initialChoices = await settings.ListAsync(ct);
        var initialVisibleFeeds = await news.ListAsync(ct);
        var visibilityToken = alice.ChangeToken;

        // Act
        await settings.SetEnabledAsync(NewsChoice, true, ct);
        var notified = visibilityToken.HasChanged;
        var enabledFeeds = await news.ListAsync(ct);
        var sample = enabledFeeds.Single(feed => feed.Id != rss);
        var source = (await alice.ReadFeedAsync(sample.Id, ct))!;
        var read = source.Features.Get<IFeedEntriesFeature>()!;
        var initialEntries = await read.ReadAsync(ct);
        var duplicateFailure = await Record.ExceptionAsync(() => news.AddAsync(source.Url.AbsoluteUri, ct));

        var first = await RunSyncAsync(app, alice, await QueueNewsAsync(alice, ct), ct);
        var saved = (await news.ReadDigestAsync(ct)).Where(entry => entry.SubscriptionId == sample.Id).ToArray();
        await settings.SetEnabledAsync(NewsChoice, false, ct);
        await settings.SetEnabledAsync(NewsChoice, true, ct);
        var restoredFeeds = await news.ListAsync(ct);
        var repeat = await RunSyncAsync(app, alice, await QueueNewsAsync(alice, ct), ct);
        var restoredDigest = await news.ReadDigestAsync(ct);
        var finalChoices = await settings.ListAsync(ct);
        var finalFeeds = await news.ListAsync(ct);

        // Assert
        Assert.IsAssignableFrom<IIntegrationProviderFeatures>(settings);
        Assert.Equal(rss, Assert.Single(initialFeeds).Id);
        Assert.All(initialChoices, choice => Assert.False(choice.Enabled));
        Assert.Equal(rss, Assert.Single(initialVisibleFeeds).Id);
        Assert.True(notified);
        Assert.Single(enabledFeeds, feed => feed.Id != rss);
        Assert.Equal("Sample News (Test provider)", sample.Title);
        Assert.Null(sample.LastSuccessfulRefreshAtUtc);
        Assert.Empty(sample.FeedUrl);
        Assert.IsAssignableFrom<IFeedSource>(source);
        Assert.IsAssignableFrom<IFeedEntriesFeature>(read);
        Assert.Equal(3, initialEntries.Entries?.Count);
        Assert.IsType<FeedInputException>(duplicateFailure);

        var firstProgress = AssertRefresh(first);
        Assert.Equal((WorkItemStatus.Completed, 1, 0), (firstProgress.Status, firstProgress.SuccessfulSteps, firstProgress.FailedSteps));
        Assert.Equal(3, saved.Length);
        Assert.All(saved, entry =>
        {
            Assert.StartsWith("Sample:", entry.Title);
            Assert.False(string.IsNullOrWhiteSpace(entry.Excerpt));
            Assert.Null(entry.Url);
            Assert.Equal(ArticleAvailability.FeedExcerptOnly, entry.ArticleStatus);
        });
        Assert.Equal("No new or updated news.", AssertRefresh(repeat).Message);
        Assert.Equal(saved, restoredDigest.Where(entry => entry.SubscriptionId == sample.Id));
        Assert.True(Assert.Single(finalChoices, choice => choice.Id == NewsChoice).Enabled);
        Assert.Equal(sample.Id, Assert.Single(finalFeeds, feed => feed.Id != rss).Id);
        Assert.NotNull(Assert.Single(restoredFeeds, feed => feed.Id == sample.Id).LastSuccessfulRefreshAtUtc);
        Assert.Equal(0, transport.Calls);
        Assert.Empty(chat.ReceivedCalls());
    }

    [PostgresTheory]
    [InlineData("disabled")]
    [InlineData("production")]
    [InlineData("other-owner")]
    public async Task SavedSampleNewsIsHiddenWhenTheOwnerOrDevelopmentChoiceDoesNotMatch(string boundary)
    {
        // Arrange
        var disabled = boundary == "disabled";
        var production = boundary == "production";
        var otherOwner = boundary == "other-owner";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = timeout.Token;
        await using var database = await fixture.CreateEmptyAsync();
        var transport = new UnexpectedNewsHttp();
        var chat = Substitute.For<IChatClient>();
        await using var app = await BuildNewsHostAsync(database.ConnectionString, transport, chat, ct);
        var owner = await ResolveOwnerAsync(app, "alice", ct);
        var rss = await SeedPausedFeedAsync(database, owner, ct);
        await using var alice = await OpenAsync(app, owner);
        var sample = await SeedSampleNewsAsync(app, alice, rss, ct);
        var stale = (await alice.ReadFeedAsync(sample.Id, ct))!.Features.Get<IFeedEntriesFeature>()!;
        var queued = otherOwner ? null : await QueueNewsAsync(alice, ct);
        await using var productionApp = production ? BuildProduction(database.ConnectionString) : null;
        await using var separateUser = disabled ? null
            : await OpenAsync(productionApp ?? app, otherOwner ? await ResolveOwnerAsync(app, "bob", ct) : owner);
        var user = separateUser ?? alice;

        // Act
        if (disabled)
            await FeatureSettings(alice).SetEnabledAsync(NewsChoice, false, ct);
        var staleFailure = disabled ? await Record.ExceptionAsync(() => stale.ReadAsync(ct)) : null;
        var source = await user.ReadFeedAsync(sample.Id, ct);
        var feeds = await user.News.Subscriptions.ListAsync(ct);
        var digest = await user.News.Subscriptions.ReadDigestAsync(ct);
        var skipped = queued is null ? default : await RunSyncAsync(productionApp ?? app, user, queued, ct);

        // Assert
        if (disabled)
            Assert.IsType<FeedInputException>(staleFailure);
        Assert.Null(source);
        if (otherOwner)
        {
            Assert.Empty(feeds);
            Assert.Empty(digest);
        }
        else
        {
            Assert.Equal(rss, Assert.Single(feeds).Id);
            Assert.Equal(rss, Assert.Single(digest).SubscriptionId);
            var skippedProgress = AssertRefresh(skipped);
            Assert.Equal((WorkItemStatus.Completed, 0, 0), (skippedProgress.Status, skippedProgress.SuccessfulSteps, skippedProgress.FailedSteps));
        }
        Assert.Equal(0, transport.Calls);
        Assert.Empty(chat.ReceivedCalls());
    }

    [PostgresFact]
    public async Task RefreshingRssUsesThePersistedCredentialRevisionEvenWhenTheOwnerHasAnOlderFeed()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = timeout.Token;
        await using var database = await fixture.CreateEmptyAsync();
        var transport = new UnexpectedNewsHttp();
        var chat = Substitute.For<IChatClient>();
        await using var app = await BuildNewsHostAsync(database.ConnectionString, transport, chat, ct, echoRevision: true);
        var owner = await ResolveOwnerAsync(app, "alice", ct);
        var rss = await SeedPausedFeedAsync(database, owner, ct);
        await using var alice = await OpenAsync(app, owner);
        var staleRss = await alice.ReadFeedAsync(rss, ct);
        var newRevision = Guid.NewGuid();
        await using (var db = await database.CreateNewsContextFactory().CreateDbContextAsync(ct))
            await db.Database.ExecuteSqlAsync($"""
                UPDATE news.subscriptions SET "IsPaused" = FALSE, "CredentialRevision" = {newRevision} WHERE "Id" = {rss}
                """, ct);
        await QueueNewsAsync(alice, ct);
        await using var claimScope = await app.Services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var services = claimScope.ServiceProvider;

        // Act
        var cachedRss = await alice.ReadFeedAsync(rss, ct);
        var claim = await services.GetRequiredService<IJobClaimStore>().ClaimAsync(ct);
        var execution = TestUsers.Execution(claim!, services.GetRequiredService<IJobLeaseStore>(), user: alice, connection: JobConnection.None);
        await services.GetRequiredService<IJobHandler<NewsRefreshPayload>>().RunAsync(new([rss], []), execution, ct);
        var refreshedDigest = await alice.News.Subscriptions.ReadDigestAsync(ct);

        // Assert
        Assert.NotNull(staleRss);
        Assert.Same(staleRss, cachedRss);
        Assert.IsType<JobSnapshot>(claim);
        Assert.Contains(refreshedDigest, entry => entry.SubscriptionId == rss && entry.Key == newRevision.ToString("N"));
        Assert.Equal(0, transport.Calls);
        Assert.Empty(chat.ReceivedCalls());
    }

    private static Task<WebApplication> BuildNewsHostAsync(string connectionString, UnexpectedNewsHttp transport,
        IChatClient chat, CancellationToken ct, bool echoRevision = false)
    {
        var builder = NewBuilder(connectionString);
        builder.Services.AddSingleton<IHttpMessageHandlerBuilderFilter>(transport);
        builder.Services.AddSingleton(chat);
        if (echoRevision)
            builder.TayOs.AddFeatureProvider<IFeedFeatureContext, RevisionEchoFeed>(order: 1);
        return BuildMigratedAsync(builder, ct);
    }

    private static async Task<Guid> SeedPausedFeedAsync(PostgresTestDatabase database, Guid owner, CancellationToken ct)
    {
        var factory = database.CreateNewsContextFactory();
        var rss = await NewsTestData.AddFeedAsync(factory, owner, RssUrl, "Unrelated RSS");
        await NewsTestData.AddEntryAsync(factory, owner, rss, "rss-story", "Unrelated story",
            null, TimeProvider.System.GetUtcNow(), false);
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"UPDATE news.subscriptions SET \"IsPaused\" = TRUE WHERE \"Id\" = {rss}", ct);
        return rss;
    }

    private static async Task<NewsSubscriptionView> SeedSampleNewsAsync(WebApplication app, ITayOsUser user, Guid rss, CancellationToken ct)
    {
        await FeatureSettings(user).SetEnabledAsync(NewsChoice, true, ct);
        var sample = (await user.News.Subscriptions.ListAsync(ct)).Single(feed => feed.Id != rss);
        await SeedRefreshAsync(app, user, await QueueNewsAsync(user, ct), ct);
        return sample;
    }

    private static Task<WorkItemProgress> QueueNewsAsync(ITayOsUser user, CancellationToken ct) =>
        user.Jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), NewsRefreshRequest.Source, NewsRefreshRequest.Title, Kind: NewsJobKinds.RefreshNews), ct);

    private static WorkItemProgress AssertRefresh((bool Ran, WorkItemProgress? Progress) result)
    {
        Assert.True(result.Ran);
        return Assert.IsType<WorkItemProgress>(result.Progress);
    }

    private sealed class RevisionEchoFeed : IFeatureProvider<IFeedFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IFeedFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.Host.Url.AbsoluteUri == RssUrl)
                context.Host.Features.Set<IFeedEntriesFeature>(new Reader(context.Host.Url, context.CredentialRevision));
            return next();
        }

        private sealed record Reader(Uri Url, Guid Revision) : IFeedEntriesFeature
        {
            public Task<FeedRead<FeedItem, FeedMetadata>> ReadAsync(CancellationToken ct) =>
                Task.FromResult<FeedRead<FeedItem, FeedMetadata>>(new(Url,
                    [new(Revision.ToString("N"), "Reconnected feed", null, "Local test story", null)], null, null));
        }
    }

    private sealed class UnexpectedNewsHttp : IHttpMessageHandlerBuilderFilter
    {
        internal int Calls;

        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            if (builder.Name == "news-public")
                builder.AdditionalHandlers.Add(new Fail(this));
        };

        private sealed class Fail(UnexpectedNewsHttp owner) : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref owner.Calls);
                throw new InvalidOperationException("Sample News must not fetch HTTP.");
            }
        }
    }

    private static WebApplication BuildProduction(string connectionString)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Taylor OS test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = TimeProvider.System.GetUtcNow();
        using var certificate = request.CreateSelfSigned(now.AddHours(-1), now.AddHours(1));
        var password = Guid.NewGuid().ToString("N");
        var certificatePath = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Pkcs12, password));
            return DashboardHost.Build(NewBuilder(connectionString, new()
            {
                ["DataProtection:CertificatePath"] = certificatePath,
                ["DataProtection:CertificatePassword"] = password
            }, Environments.Production));
        }
        finally
        {
            File.Delete(certificatePath);
        }
    }

    private static WebApplicationBuilder NewBuilder(string connectionString, Dictionary<string, string?>? settings = null,
        string? environment = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(DashboardHost).Assembly.GetName().Name,
            EnvironmentName = environment ?? Environments.Development
        }).UseSettings(new Dictionary<string, string?>(settings ?? [])
        {
            ["ConnectionStrings:taylordb"] = connectionString,
            ["JobRunner:PollInterval"] = "00:00:00.050"
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.AddAuthentication(options => options.DefaultAuthenticateScheme = TestScheme)
            .AddScheme<AuthenticationSchemeOptions, TestAuthentication>(TestScheme, _ => { });
        return builder;
    }

    private sealed class SeedBeforeWorkers(IServiceProvider services, bool provider, TimeProvider clock) : IHostedService
    {
        public Guid Owner { get; private set; }
        public string? Alias { get; private set; }
        public IChangeToken? InboxChanged { get; private set; }
        public IChangeToken? CalendarChanged { get; private set; }

        public async Task StartAsync(CancellationToken ct)
        {
            Owner = await services.GetRequiredService<AppUserStore>().ResolveAsync("https://issuer.example.test", "module-owner", null, ct);
            if (!provider)
                return;
            await using var user = await services.OpenUserAsync(Owner, ct);
            var accounts = user.AccountConnections();
            Assert.Equal("connected", await accounts.SaveAsync(SyncProvider.ProviderKind.Id, null,
                new("synthetic-subject", "Synthetic connection"), new("synthetic-access", "synthetic-refresh",
                    clock.GetUtcNow().AddHours(1), SyncProvider.ClientId), ct,
                MailAccountAccess.Read | CalendarAccountAccess.Read));
            Alias = Assert.Single(await user.ReadAccountsAsync(ct)).Alias;
            var changes = user.Changes;
            InboxChanged = changes.Watch(MailChangeTopics.Inbox(Alias));
            CalendarChanged = changes.Watch(CalendarChangeTopics.Calendar(Alias));
        }

        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class SyncProvider(TimeProvider clock) : IAccountProvider, IFeatureProvider<IAccountFeatureContext>,
        IInboxChangesFeature, ICalendarReadFeature
    {
        public const string ClientId = "synthetic-module-client";
        public const string Subject = "Synthetic Inbox message";
        public const string CalendarName = "Synthetic primary calendar";
        public static readonly AccountProviderKind ProviderKind = new("synthetic", "Synthetic");
        public AccountProviderKind Kind => ProviderKind;

        public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.ProviderRow<SyntheticAccountRow>() is not null)
            {
                context.Bind<IInboxChangesFeature>(() => this);
                context.Bind<ICalendarReadFeature>(() => this);
            }
            return next();
        }

        public Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct) =>
            Task.FromResult(new InboxChanges([new("message-1", "Sender <sender@example.test>", Subject, clock.GetUtcNow(), false, null)],
                [], "synthetic-cursor", HasMore: false, IsFullSnapshot: true));

        public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct) =>
            Task.FromResult<ProviderCalendar[]>([new("primary", CalendarName, [])]);
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Guid.TryParse(Request.Headers[OwnerHeader], out var owner))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, owner.ToString())], TestScheme);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), TestScheme)));
        }
    }
}
