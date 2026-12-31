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
using TayOs.Provider.Rss;
using TayOs.Plugins;
using TayOs.Provider.Microsoft;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Services.News;
using TayOs.Tasks;
using TayOs.Tests.Infrastructure;
using TayOs.Today;
using Xunit;
using Weather = TayOs.Weather;
using static TayOs.Weather.WeatherPlaceUserExtensions;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class ProviderStartupTests(PostgresFixture fixture)
{
    private const string TestScheme = "ProviderStartup";
    private const string OwnerHeader = "X-Test-Owner";

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DashboardPluginMigrationsShareEfServicesWithoutSharingModels()
    {
        await using var app = DashboardHost.Build(NewBuilder("Host=unused;Database=unused;Username=unused"));
        using var scope = app.Services.CreateScope();
        var migrations = scope.ServiceProvider.GetServices<IDatabaseMigration>().ToArray();
        var modelSources = new HashSet<IModelSource>(ReferenceEqualityComparer.Instance);
        foreach (var migration in migrations)
        {
            await using var context = await migration.CreateContextAsync(default);
            modelSources.Add(context.GetService<IModelSource>());
            Assert.Equal([migration.Name], context.Model.GetEntityTypes().Select(entity => entity.PluginName())
                .OfType<string>().Distinct());
        }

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
        Assert.Equal([HomeAccountAccess.ReadId, TasksAccountAccess.ReadId], provider.Areas.Where(area => area.GrantOnly).Select(area => area.Id).Order(StringComparer.Ordinal));
        Assert.True(provider.SupportsSetup(CalendarAccountAccess.Read));
        Assert.False(provider.SupportsSetup(TasksAccountAccess.Read));
        Assert.False(provider.SupportsSetup(HomeAccountAccess.Read));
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
            "agents", "ai", "caldav", "calendar", "github", "google", "homeassistant", "ics", "immich", "jellyfin", "jobs", "mail", "microsoft",
            "mountains", "news", "rss", "tasks", "test_provider", "today", "traffic", "weather"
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
    public async Task TestProviderGatesTheNormalTasksPathIncludingSavedDataAndPreviouslyQueuedRefresh()
    {
        const string providerId = "test-provider";
        const string featureId = "tasks";
        const string alias = "sample:test-provider";
        await using var database = await fixture.CreateEmptyAsync();
        await using var app = DashboardHost.Build(NewBuilder(database.ConnectionString));
        await app.Services.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(default);
        var owners = app.Services.GetRequiredService<AppUserStore>();
        var aliceId = await owners.ResolveAsync("https://issuer.example.test", "alice", null, default);
        var bobId = await owners.ResolveAsync("https://issuer.example.test", "bob", null, default);
        await using var alice = await OpenAsync(app, aliceId);
        await using var bob = await OpenAsync(app, bobId);
        using var dashboard = app.Services.CreateScope();
        var requirement = dashboard.ServiceProvider.GetServices<IPaneView>().OfType<TodayPaneView>().Single().Visibility.Requirement!;
        var failures = dashboard.ServiceProvider.GetRequiredService<IPaneFailures>();
        Task<bool?> TodayAvailableAsync() => requirement.ReadAsync(alice, failures,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, default);
        var settings = FeatureSettings(alice);
        // The provider needs no separate opt-in; choosing sample data is its setup.
        Assert.True(Assert.Single(await alice.Providers.ListAsync(default), choice => choice.Provider.Id == providerId).Enabled);
        Assert.Null(await alice.ReadAccountAsync(alias, default));
        Assert.False(await TodayAvailableAsync());
        Assert.False((await ReadTasksChoiceAsync(settings)).Enabled);
        Assert.Empty(await alice.Tasks.Snapshots.ReadAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(alice));

        var beforeEnable = alice.ChangeToken;
        await settings.SetEnabledAsync(featureId, true, default);
        Assert.True(beforeEnable.HasChanged);
        Assert.True(await TodayAvailableAsync());
        var account = Assert.Single(await alice.ReadAccountsAsync(default));
        Assert.Equal(alias, account.Alias);
        Assert.Null(account.Features.Get<ITaskWriteFeature>());
        var read = Assert.IsAssignableFrom<ITaskReadFeature>(account.Features.Get<ITaskReadFeature>());
        var list = Assert.Single(await read.ListListsAsync(default));
        Assert.False((await ReadTasksChoiceAsync(FeatureSettings(bob))).Enabled);
        Assert.Empty(await bob.Tasks.Snapshots.ReadAsync(default));
        Assert.Null(await bob.ReadAccountAsync(alias, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(bob));

        var worker = app.Services.GetServices<IHostedService>().OfType<JobWorker>().Single();
        var refresh = await QueueAsync(alice);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.Equal(WorkItemStatus.Completed, (await alice.Jobs.GetByIdAsync(refresh.Id))?.Status);
        var snapshot = Assert.Single(await alice.Tasks.Snapshots.ReadAsync(default));
        Assert.Equal(TaskSourceStatus.Fresh, snapshot.Status);
        Assert.False(snapshot.HasWriteGrant);
        Assert.False(snapshot.CanArchive);
        Assert.False(snapshot.CanChangeAccess);
        var items = Assert.Single(snapshot.Lists).Items;
        Assert.Contains(items, item => !item.IsCompleted && item.Fields.Due is { } due && due is DateDue);
        Assert.Contains(items, item => !item.IsCompleted && item.Fields.Due is { } due && due is TimedDue);
        Assert.Contains(items, item => item.IsCompleted);

        var queued = await QueueAsync(alice);
        var beforeDisable = alice.ChangeToken;
        await settings.SetEnabledAsync(featureId, false, default);
        var denied = await Assert.ThrowsAsync<AccountProviderException>(() => read.ListTasksAsync(list.Key, default));
        Assert.Equal(AccountProviderFailure.NotFound, denied.Failure);
        Assert.True(beforeDisable.HasChanged);
        Assert.False(await TodayAvailableAsync());
        Assert.Empty(await alice.Tasks.Snapshots.ReadAsync(default));
        Assert.Null(await alice.ReadAccountAsync(alias, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(alice));
        Assert.True(await worker.ClaimAndRunAsync(default));
        var failure = Assert.IsType<WorkItemProgress>(await alice.Jobs.GetByIdAsync(queued.Id));
        Assert.Equal((WorkItemStatus.Failed, "tasks_unavailable"), (failure.Status, failure.ErrorCode));
        Assert.Null(await alice.Jobs.RetryAsync(queued.Id));

        await using var restarted = DashboardHost.Build(NewBuilder(database.ConnectionString));
        await using var resumed = await OpenAsync(restarted, aliceId);
        Assert.False((await ReadTasksChoiceAsync(FeatureSettings(resumed))).Enabled);
        await FeatureSettings(resumed).SetEnabledAsync(featureId, true, default);
        var restored = Assert.Single(await resumed.Tasks.Snapshots.ReadAsync(default));
        Assert.Equal(snapshot.Source, restored.Source);
        Assert.Equal(items.OrderBy(item => item.Key.TaskId), Assert.Single(restored.Lists).Items.OrderBy(item => item.Key.TaskId));

        var pending = await QueueAsync(resumed);
        await using var production = BuildProduction(database.ConnectionString);
        await using var productionUser = await OpenAsync(production, aliceId);
        Assert.DoesNotContain(await productionUser.Providers.ListAsync(default), choice => choice.Provider.Id == providerId);
        Assert.Null(productionUser.Features.GetKeyed<IIntegrationProviderFeatures>(providerId));
        Assert.Null(await productionUser.ReadAccountAsync(alias, default));
        Assert.Empty(await productionUser.Tasks.Snapshots.ReadAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => QueueAsync(productionUser));
        Assert.True(await production.Services.GetServices<IHostedService>().OfType<JobWorker>().Single().ClaimAndRunAsync(default));
        Assert.Equal("tasks_unavailable", (await productionUser.Jobs.GetByIdAsync(pending.Id))?.ErrorCode);
        Assert.Null(await productionUser.Jobs.RetryAsync(pending.Id));

        static ValueTask<IOpenTayOsUser> OpenAsync(WebApplication host, Guid owner) =>
            host.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(owner));
        static Task<WorkItemProgress> QueueAsync(ITayOsUser user) =>
            user.Jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), "Tasks", "Refresh", Kind: TaskJobKinds.Refresh, ConnectionAlias: alias));
        static IIntegrationProviderFeatures FeatureSettings(ITayOsUser user) =>
            Assert.IsAssignableFrom<IIntegrationProviderFeatures>(user.Features.GetKeyed<IIntegrationProviderFeatures>(providerId));
        static async Task<IntegrationFeatureChoice> ReadTasksChoiceAsync(IIntegrationProviderFeatures settings) =>
            Assert.Single(await settings.ListAsync(default), choice => choice.Id == featureId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void InboxMappingSkipsMailboxesWithoutMailAndLabelsUnknownProviders()
    {
        var accounts = new ConnectedAccountSettings([], _ => null);
        var mailbox = new InboxMailboxView("unknown:mail", "unknown-provider", "Unknown mailbox",
            InboxSyncStatus.NeverSynced, null, null, null, false);
        var noMail = new InboxMailboxView("unknown:tasks", "unknown-provider", "Tasks only",
            InboxSyncStatus.NeverSynced, null, null, null, false) { CanReadMail = false };

        Assert.Equal("unknown-provider", Assert.Single(InboxPaneMapping.ToPaneMailboxes([mailbox, noMail], accounts)).ProviderLabel);
    }

    [PostgresFact]
    public async Task TestProviderRefreshesSampleMailAndCalendarWithIndependentLiveGates()
    {
        const string providerId = "test-provider";
        const string alias = "sample:test-provider";
        const string calendarId = "sample-calendar";
        const string messageId = "demo-checklist";
        await using var database = await fixture.CreateEmptyAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var builder = NewBuilder(database.ConnectionString, new() { ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = "https://dashboard.example.test" });
        var clock = new FakeTimeProvider(TimeProvider.System.GetUtcNow());
        builder.Services.AddSingleton<TimeProvider>(clock);
        var embeddings = Substitute.For<IEmbeddingGenerator<string, Embedding<float>>>();
        embeddings.GetService(typeof(EmbeddingGeneratorMetadata)).Returns(new EmbeddingGeneratorMetadata(
            "test", default, "test-model", 1536));
        builder.Services.AddSingleton(embeddings);
        RegisterSyncProvider(builder.TayOs);
        await using var app = DashboardHost.Build(builder);
        await app.Services.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(ct);
        var seed = new SeedBeforeWorkers(app.Services, provider: true, clock);
        await seed.StartAsync(ct);
        var real = Assert.IsType<string>(seed.Alias);
        await using var alice = await app.Services.OpenUserAsync(seed.Owner, ct);
        var worker = app.Services.GetServices<IHostedService>().OfType<JobWorker>().Single();
        var otherOwner = await app.Services.GetRequiredService<AppUserStore>().ResolveAsync("https://issuer.example.test", "sample-bob", null, ct);
        await using var bob = await app.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(otherOwner));
        var settings = FeatureSettings(alice);

        Assert.All(await settings.ListAsync(ct), choice => Assert.False(choice.Enabled));
        await RefreshAsync(real, MailJobKinds.SyncInbox);
        await RefreshAsync(real, CalendarJobKinds.SyncCalendar);
        Assert.True(await alice.CalendarAgenda.SetIncludedAsync(real, "primary", included: false, ct));
        // The sample account appears as a mailbox only while its mail choice is on.
        var today = Assert.IsAssignableFrom<ITodayPaneInbox>(alice.Features.Get<ITodayPaneInbox>());
        var paneInbox = Assert.IsAssignableFrom<IMailPaneInbox>(alice.Features.Get<IMailPaneInbox>());
        var paneQuery = new PaneInboxQuery(null, null, false, PaneInboxSort.Newest, new Dictionary<PaneInboxGroup, int>());
        await settings.SetEnabledAsync("tasks", true, ct);
        Assert.Equal(TasksAccountAccess.Read, (await alice.ReadAccountAsync(alias, ct))?.Access);
        Assert.Equal([real], (await today.GetTodayAsync(ct)).Mailboxes.Select(mailbox => mailbox.Alias));
        Assert.Equal([real], (await paneInbox.GetOverviewAsync(paneQuery, ct)).Mailboxes.Select(mailbox => mailbox.Alias));
        await settings.SetEnabledAsync("tasks", false, ct);

        await settings.SetEnabledAsync("mail", true, ct);
        Assert.Equal((alias, "Test provider"), (await today.GetTodayAsync(ct)).Mailboxes
            .Where(mailbox => mailbox.Alias == alias).Select(mailbox => (mailbox.Alias, mailbox.ProviderLabel)).Single());
        Assert.Equal((alias, "Test provider"), (await paneInbox.GetOverviewAsync(paneQuery, ct)).Mailboxes
            .Where(mailbox => mailbox.Alias == alias).Select(mailbox => (mailbox.Alias, mailbox.ProviderLabel)).Single());
        var mailAccount = Assert.IsAssignableFrom<IConnectedAccount>(await alice.ReadAccountAsync(alias, ct));
        Assert.Equal(MailAccountAccess.Read, mailAccount.Access);
        Assert.Null(mailAccount.Features.Get<IMailMoveFeature>());
        var staleMail = Assert.IsAssignableFrom<IInboxChangesFeature>(mailAccount.Features.Get<IInboxChangesFeature>());
        await RefreshAsync(alias, MailJobKinds.SyncInbox);
        var inbox = await alice.Mail.Inbox.GetOverviewAsync(new(), ct);
        var sampleIds = SampleMessageIds(inbox);
        Assert.True(sampleIds.Length > 1);
        Assert.Contains(inbox.Inbox.Messages, message => message.MailboxAlias == real && message.Subject == SyncProvider.Subject);
        var selected = Assert.IsType<InboxMessageView>(await alice.Mail.Inbox.GetMessageAsync(alias, messageId, ct));
        Assert.StartsWith("Sample:", selected.Subject, StringComparison.Ordinal);
        var content = Assert.IsType<MailContent>(await alice.Mail.Content.ReadMessageAsync(alias, messageId, ct));
        Assert.Contains("dashboard", content.Body);
        await alice.Mail.Classifications.SaveAsync(null, [new(content.Id, content.Subject, MailCategory.Read, "Sample reason.")], ct);
        var liveInbox = await alice.Mail.Inbox.GetTodayAsync(ct);
        Assert.Contains(liveInbox.NeedsYou.Messages, message => message.MailboxAlias == alias && message.MessageId == messageId);
        var bodies = Assert.IsAssignableFrom<IMessageBodyFeature>(mailAccount.Features.Get<IMessageBodyFeature>());
        Assert.Contains("Open Mail", (await bodies.ReadBodyAsync(messageId, _ => Task.CompletedTask, ct)).Body);
        Assert.Null(await alice.CalendarAgenda.ReadIncludedCalendarAsync(alias, calendarId, ct));

        await settings.SetEnabledAsync("calendar", true, ct);
        var both = Assert.IsAssignableFrom<IConnectedAccount>(await alice.ReadAccountAsync(alias, ct));
        Assert.Equal(MailAccountAccess.Read | CalendarAccountAccess.Read, both.Access);
        Assert.Null(both.Features.Get<ICalendarWriteFeature>());
        var staleCalendar = Assert.IsAssignableFrom<ICalendarReadFeature>(both.Features.Get<ICalendarReadFeature>());
        await RefreshAsync(alias, CalendarJobKinds.SyncCalendar);
        var sampleCalendar = Assert.IsType<CalendarReadSelection>(await alice.CalendarAgenda.ReadIncludedCalendarAsync(alias, calendarId, ct)).Calendar;
        Assert.Equal("Sample Calendar", sampleCalendar.Name);
        Assert.Contains(sampleCalendar.Events, entry => entry.AllDayStart is null && entry.Start > clock.GetUtcNow());
        Assert.Contains(sampleCalendar.Events, entry => entry.AllDayStart is not null);
        var agenda = await alice.CalendarAgenda.ReadAsync(ct);
        Assert.Contains("primary", Assert.Single(agenda, account => account.Id == real).Excluded);
        Assert.Contains(CalendarAgenda.Create(agenda.Select(account => account.Included), clock.GetUtcNow(), TimeZoneInfo.Utc)
            .Days[0].Events, entry => entry.Id == "sample-demo-day");
        var paper = await alice.ServiceProvider.GetRequiredService<ITodayPaperSource>().ReadAsync(alice, TimeZoneInfo.Utc, null, ct);
        Assert.Empty(paper.Sections.Single(section => section.Descriptor.Id == "agenda").Content.Items);
        Assert.DoesNotContain(paper.Sections.Single(section => section.Descriptor.Id == "mail").Content.Items.OfType<PaperCorrespondence>(),
            item => item.Facts.MailboxAlias == alias);

        var staleMailJob = await QueueAsync(alias, MailJobKinds.SyncInbox);
        await settings.SetEnabledAsync("mail", false, ct);
        Assert.Empty(SampleMessageIds(await alice.Mail.Inbox.GetOverviewAsync(new(), ct)));
        Assert.Null(await alice.Mail.Inbox.GetMessageAsync(alias, messageId, ct));
        Assert.NotNull(await alice.Mail.Inbox.GetMessageAsync(real, "message-1", ct));
        Assert.NotNull(await alice.CalendarAgenda.ReadIncludedCalendarAsync(alias, calendarId, ct));
        Assert.Equal(AccountProviderFailure.NotFound,
            (await Assert.ThrowsAsync<AccountProviderException>(() => staleMail.ReadChangesAsync(null, false, ct))).Failure);
        await AssertRanAsync(staleMailJob, WorkItemStatus.Failed);

        await settings.SetEnabledAsync("mail", true, ct);
        var staleCalendarJob = await QueueAsync(alias, CalendarJobKinds.SyncCalendar);
        await settings.SetEnabledAsync("calendar", false, ct);
        Assert.Null(await alice.CalendarAgenda.ReadIncludedCalendarAsync(alias, calendarId, ct));
        Assert.NotNull(await alice.Mail.Inbox.GetMessageAsync(alias, messageId, ct));
        Assert.Equal(AccountProviderFailure.NotFound,
            (await Assert.ThrowsAsync<AccountProviderException>(() => staleCalendar.ReadCalendarsAsync(clock.GetUtcNow(), clock.GetUtcNow().AddDays(1), ct))).Failure);
        await AssertRanAsync(staleCalendarJob, WorkItemStatus.Reconnect);

        await settings.SetEnabledAsync("calendar", true, ct);
        await RefreshAsync(alias, MailJobKinds.SyncInbox);
        await RefreshAsync(alias, CalendarJobKinds.SyncCalendar);
        Assert.Equal(sampleIds, SampleMessageIds(await alice.Mail.Inbox.GetOverviewAsync(new(), ct)));
        Assert.Equal(sampleCalendar.Events.Select(entry => entry.Id),
            (await alice.CalendarAgenda.ReadIncludedCalendarAsync(alias, calendarId, ct))!.Calendar.Events.Select(entry => entry.Id));
        Assert.Single(await alice.ReadAccountsAsync(ct), account => account.Alias == alias);
        Assert.DoesNotContain(await alice.Jobs.GetAllAsync(ct), job => job.ConnectionAlias == alias && job.Kind == MailJobKinds.EmbedMessages);
        Assert.False(Assert.Single(await settings.ListAsync(ct), choice => choice.Id == "tasks").Enabled);
        Assert.Empty(SampleMessageIds(await bob.Mail.Inbox.GetOverviewAsync(new(), ct)));
        Assert.Null(await bob.CalendarAgenda.ReadIncludedCalendarAsync(alias, calendarId, ct));

        Assert.Equal(sampleIds, SampleMessageIds(await alice.Mail.Inbox.GetOverviewAsync(new(), ct)));
        Assert.NotNull(await alice.CalendarAgenda.ReadIncludedCalendarAsync(alias, calendarId, ct));

        await using var production = BuildProduction(database.ConnectionString);
        await using var productionUser = await production.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(seed.Owner));
        Assert.Null(await productionUser.ReadAccountAsync(alias, ct));
        Assert.Null(await productionUser.Mail.Inbox.GetMessageAsync(alias, messageId, ct));
        Assert.Null(await productionUser.CalendarAgenda.ReadIncludedCalendarAsync(alias, calendarId, ct));

        Task<WorkItemProgress> QueueAsync(string connection, JobKind kind) =>
            alice.Jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), "dashboard", "Refresh", Kind: kind, ConnectionAlias: connection), ct);
        async Task AssertRanAsync(WorkItemProgress job, WorkItemStatus status)
        {
            Assert.True(await worker.ClaimAndRunAsync(ct));
            var progress = Assert.IsType<WorkItemProgress>(await alice.Jobs.GetByIdAsync(job.Id, ct));
            Assert.True(progress.Status == status, $"{job.Kind}: expected {status}, got {progress.Status} ({progress.ErrorCode}).");
        }
        async Task RefreshAsync(string connection, JobKind kind) =>
            await AssertRanAsync(await QueueAsync(connection, kind), WorkItemStatus.Completed);
        static string[] SampleMessageIds(InboxOverview overview) =>
            [.. overview.Inbox.Messages.Where(message => message.MailboxAlias == alias).Select(message => message.MessageId).Order()];
        static IIntegrationProviderFeatures FeatureSettings(ITayOsUser user) =>
            Assert.IsAssignableFrom<IIntegrationProviderFeatures>(user.Features.GetKeyed<IIntegrationProviderFeatures>(providerId));
    }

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

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestWeatherUsesNormalPlaceReadsAndHidesItsReadingsWhenItsChoiceIsOff(bool liveWeatherEnabled)
    {
        const string providerId = "test-provider";
        const string featureId = "weather";
        var requests = 0;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 23, 30, 0, TimeSpan.Zero));
        await using var database = await fixture.CreateEmptyAsync();
        var builder = NewBuilder(database.ConnectionString, liveWeatherEnabled ? new()
        {
            ["Weather:AllowNonCommercialOpenMeteo"] = "true",
            ["Weather:GeocodingUrl"] = "https://weather.example.test/",
            ["Weather:ForecastUrl"] = "https://weather.example.test/",
            ["Weather:RadarUrl"] = "https://weather.example.test/",
            ["Weather:AlertsUrl"] = "https://weather.example.test/",
        } : null);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.ConfigureHttpClientDefaults(client => client.AddHttpMessageHandler(
            () => new RejectOutboundWeather(() => Interlocked.Increment(ref requests))));
        await using var app = DashboardHost.Build(builder);
        await app.Services.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(default);
        var owners = app.Services.GetRequiredService<AppUserStore>();
        var aliceId = await owners.ResolveAsync("https://issuer.example.test", "alice", null, default);
        var bobId = await owners.ResolveAsync("https://issuer.example.test", "bob", null, default);
        await using var alice = await app.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(aliceId));
        var inputs = Assert.IsAssignableFrom<IWeatherPaneInputs>(alice.Features.Get<IWeatherPaneInputs>());
        var settingsInputs = Assert.IsAssignableFrom<IWeatherSettingsInputs>(alice.Features.Get<IWeatherSettingsInputs>());
        var settings = Assert.IsAssignableFrom<IIntegrationProviderFeatures>(
            alice.Features.GetKeyed<IIntegrationProviderFeatures>(providerId));

        Assert.False(Assert.Single(await settings.ListAsync(default), choice => choice.Id == featureId).Enabled);
        var real = new Weather.WeatherLocation(1, "Portland", "Oregon", "United States", 45.52, -122.68);
        Assert.Equal(Weather.SaveWeatherPlaceResult.SavedAsDefault, await alice.SavedWeatherPlaces.SaveAsync(real, default));
        Assert.True(await alice.SavedWeatherPlaces.SetDefaultAsync(real.Id, default));
        Assert.True(await alice.SavedWeatherPlaces.SetUnitAsync(Weather.TemperatureUnit.Fahrenheit, default));
        Assert.Equal(real.Id, Assert.Single(await inputs.ListAsync(default)).Location.Id);
        var realHost = Assert.IsAssignableFrom<Weather.IWeatherPlace>(await alice.WeatherPlaces.GetAsync(real.Id, default));
        // A server that doesn't allow Open-Meteo gives real places no forecast to read.
        var realForecast = realHost.Features.Get<Weather.IForecastFeature>();
        Assert.Equal(liveWeatherEnabled, realForecast is not null);

        await settings.SetEnabledAsync(featureId, true, default);
        var places = await inputs.ListAsync(default);
        Assert.Collection(places, place => Assert.True(place.IsDefault), place => Assert.False(place.IsDefault));
        var sample = places[1].Location;
        Assert.Equal("Sample Weather Place", sample.City);
        Assert.Equal(real.Id, Assert.Single(await settingsInputs.ListAsync(default)).Location.Id);
        Assert.Equal(TemperatureUnit.Fahrenheit, await inputs.ReadUnitAsync(default));
        Assert.Same(realForecast, (await alice.WeatherPlaces.GetAsync(real.Id, default))!.Features.Get<Weather.IForecastFeature>());
        var host = Assert.IsAssignableFrom<Weather.IWeatherPlace>(await alice.WeatherPlaces.GetAsync(sample.Id, default));
        var forecast = Assert.IsAssignableFrom<Weather.IForecastFeature>(host.Features.Get<Weather.IForecastFeature>());
        var latest = Assert.IsAssignableFrom<Weather.ILatestWeatherFeature>(host.Features.Get<Weather.ILatestWeatherFeature>());
        Assert.Null(host.Features.Get<Weather.IRadarFeature>());
        Assert.Null(host.Features.Get<Weather.IAlertFeature>());
        var report = await inputs.ReadWeatherAsync(sample, default);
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
        Assert.Equal(RadarCoverage.NotCovered, (await inputs.ReadRadarAsync(sample, default)).Coverage);
        Assert.Equal(AlertCoverage.NotCovered, (await inputs.ReadAlertsAsync(sample, default)).Coverage);
        Assert.Equal(report.RetrievedAt, (await inputs.ReadLatestAsync(sample, default)).Weather!.RetrievedAt);

        await settings.SetEnabledAsync(featureId, false, default);
        Assert.Equal(Weather.LatestWeather.None, latest.Read());
        await Assert.ThrowsAsync<Weather.WeatherUnavailableException>(() => forecast.ReadWeatherAsync(default));
        await AssertHiddenAsync();
        await settings.SetEnabledAsync(featureId, true, default);
        Assert.Equal(sample.Id, Assert.Single(await inputs.ListAsync(default), place => !place.IsDefault).Location.Id);

        Assert.True(Assert.Single(await settings.ListAsync(default), choice => choice.Id == featureId).Enabled);
        Assert.Equal(sample.Id, Assert.Single(await inputs.ListAsync(default), place => !place.IsDefault).Location.Id);
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(clock.GetUtcNow(), (await inputs.ReadWeatherAsync(sample, default)).RetrievedAt);

        await using var bob = await app.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(bobId));
        Assert.Null(await bob.WeatherPlaces.GetAsync(sample.Id, default));
        await using var production = BuildProduction(database.ConnectionString);
        await using var productionUser = await production.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(aliceId));
        Assert.Null(productionUser.Features.GetKeyed<IIntegrationProviderFeatures>(providerId));
        Assert.Null(await productionUser.WeatherPlaces.GetAsync(sample.Id, default));
        Assert.Equal(real.Id, Assert.Single(await productionUser.WeatherPlaces.ListAsync(default)).Id);
        Assert.Equal(0, requests);

        async Task AssertHiddenAsync()
        {
            Assert.Null(await alice.WeatherPlaces.GetAsync(sample.Id, default));
            Assert.Equal(PlaceReadings.None, await inputs.ReadLatestAsync(sample, default));
            Assert.Equal(real.Id, Assert.Single(await inputs.ListAsync(default)).Location.Id);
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
    public async Task TestProviderNewsRefreshAndSavedReadsFollowTheCurrentOwnerChoices()
    {
        const string providerId = "test-provider";
        const string featureId = "news";
        const string rssUrl = "https://feeds.example.test/news.xml";
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var ct = timeout.Token;
        await using var database = await fixture.CreateEmptyAsync();
        var builder = NewBuilder(database.ConnectionString);
        var transport = new UnexpectedNewsHttp();
        var chat = Substitute.For<IChatClient>();
        builder.Services.AddSingleton<IHttpMessageHandlerBuilderFilter>(transport);
        builder.Services.AddSingleton(chat);
        builder.TayOs.AddFeatureProvider<IFeedFeatureContext, RevisionEchoFeed>(order: 1);
        await using var app = DashboardHost.Build(builder);
        await app.Services.GetServices<IHostedService>().OfType<DatabaseMigrator>().Single().StartingAsync(ct);
        var owners = app.Services.GetRequiredService<AppUserStore>();
        var aliceId = await owners.ResolveAsync("https://issuer.example.test", "alice", null, ct);
        var bobId = await owners.ResolveAsync("https://issuer.example.test", "bob", null, ct);
        var factory = database.CreateNewsContextFactory();
        var rss = await NewsTestData.AddFeedAsync(factory, aliceId, rssUrl, "Unrelated RSS");
        await NewsTestData.AddEntryAsync(factory, aliceId, rss, "rss-story", "Unrelated story",
            null, TimeProvider.System.GetUtcNow(), false);
        await using (var db = await factory.CreateDbContextAsync(ct))
            await db.Database.ExecuteSqlAsync($"UPDATE news.subscriptions SET \"IsPaused\" = TRUE WHERE \"Id\" = {rss}", ct);

        var users = app.Services.GetRequiredService<TayOsUsers>();
        await using var alice = await users.OpenAsync(TestUsers.Identity(aliceId));
        await using var bob = await users.OpenAsync(TestUsers.Identity(bobId));
        var settings = Assert.IsAssignableFrom<IIntegrationProviderFeatures>(alice.Features.GetKeyed<IIntegrationProviderFeatures>(providerId));
        var news = alice.News.Subscriptions;
        Assert.Equal(rss, Assert.Single(await news.ListAsync(ct)).Id);
        Assert.All(await settings.ListAsync(ct), choice => Assert.False(choice.Enabled));
        Assert.Equal(rss, Assert.Single(await news.ListAsync(ct)).Id);

        var visibilityToken = alice.ChangeToken;
        await settings.SetEnabledAsync(featureId, true, ct);
        Assert.True(visibilityToken.HasChanged);
        var sample = Assert.Single(await news.ListAsync(ct), feed => feed.Id != rss);
        Assert.Equal("Sample News (Test provider)", sample.Title);
        Assert.Null(sample.LastSuccessfulRefreshAtUtc);
        Assert.Empty(sample.FeedUrl);
        var source = Assert.IsAssignableFrom<IFeedSource>(await alice.ReadFeedAsync(sample.Id, ct));
        var read = Assert.IsAssignableFrom<IFeedEntriesFeature>(source.Features.Get<IFeedEntriesFeature>());
        Assert.Equal(3, (await read.ReadAsync(ct)).Entries?.Count);
        Assert.Null(await bob.ReadFeedAsync(sample.Id, ct));
        await Assert.ThrowsAsync<FeedInputException>(() => news.AddAsync(source.Url.AbsoluteUri, ct));

        var worker = app.Services.GetServices<IHostedService>().OfType<JobWorker>().Single();
        var first = await RunRefreshAsync(alice, worker, await QueueAsync(alice));
        Assert.Equal((WorkItemStatus.Completed, 1, 0), (first.Status, first.SuccessfulSteps, first.FailedSteps));
        var saved = (await news.ReadDigestAsync(ct)).Where(entry => entry.SubscriptionId == sample.Id).ToArray();
        Assert.Equal(3, saved.Length);
        Assert.All(saved, entry =>
        {
            Assert.StartsWith("Sample:", entry.Title);
            Assert.False(string.IsNullOrWhiteSpace(entry.Excerpt));
            Assert.Null(entry.Url);
            Assert.Equal(ArticleAvailability.FeedExcerptOnly, entry.ArticleStatus);
        });

        var queued = await QueueAsync(alice);
        await settings.SetEnabledAsync(featureId, false, ct);
        await Assert.ThrowsAsync<FeedInputException>(() => read.ReadAsync(ct));
        await AssertHiddenAsync(alice);
        var skipped = await RunRefreshAsync(alice, worker, queued);
        Assert.Equal((WorkItemStatus.Completed, 0, 0), (skipped.Status, skipped.SuccessfulSteps, skipped.FailedSteps));

        await settings.SetEnabledAsync(featureId, true, ct);
        var beforeOptOut = Assert.Single(await news.ListAsync(ct), feed => feed.Id == sample.Id);
        var repeat = await RunRefreshAsync(alice, worker, await QueueAsync(alice));
        Assert.Equal("No new or updated news.", repeat.Message);
        Assert.Equal(saved, (await news.ReadDigestAsync(ct)).Where(entry => entry.SubscriptionId == sample.Id));

        Assert.True(Assert.Single(await settings.ListAsync(ct), choice => choice.Id == featureId).Enabled);
        Assert.Equal(sample.Id, Assert.Single(await news.ListAsync(ct), feed => feed.Id != rss).Id);
        Assert.NotNull(beforeOptOut.LastSuccessfulRefreshAtUtc);
        Assert.Empty(await bob.News.Subscriptions.ListAsync(ct));
        Assert.Empty(await bob.News.Subscriptions.ReadDigestAsync(ct));

        var pending = await QueueAsync(alice);
        await using var production = BuildProduction(database.ConnectionString);
        await using var productionUser = await production.Services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(aliceId));
        await AssertHiddenAsync(productionUser);
        var productionWorker = production.Services.GetServices<IHostedService>().OfType<JobWorker>().Single();
        Assert.Equal(0, (await RunRefreshAsync(productionUser, productionWorker, pending)).SuccessfulSteps);

        await settings.SetEnabledAsync(featureId, false, ct);
        var staleRss = await alice.ReadFeedAsync(rss, ct);
        var newRevision = Guid.NewGuid();
        await using (var db = await factory.CreateDbContextAsync(ct))
            await db.Database.ExecuteSqlAsync($"""
                UPDATE news.subscriptions SET "IsPaused" = FALSE, "CredentialRevision" = {newRevision} WHERE "Id" = {rss}
                """, ct);
        Assert.Same(staleRss, await alice.ReadFeedAsync(rss, ct));
        await QueueAsync(alice);
        await using var claimScope = await app.Services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var services = claimScope.ServiceProvider;
        var claim = Assert.IsType<JobSnapshot>(await services.GetRequiredService<IJobClaimStore>().ClaimAsync(ct));
        var execution = TestUsers.Execution(claim, services.GetRequiredService<IJobLeaseStore>(), user: alice, connection: JobConnection.None);
        await services.GetRequiredService<IJobHandler<NewsRefreshPayload>>().RunAsync(new([rss], []), execution, ct);
        Assert.Contains(await news.ReadDigestAsync(ct), entry => entry.SubscriptionId == rss && entry.Key == newRevision.ToString("N"));

        Assert.Equal(0, transport.Calls);
        Assert.Empty(chat.ReceivedCalls());

        Task<WorkItemProgress> QueueAsync(ITayOsUser user) =>
            user.Jobs.QueueAsync(new(Guid.NewGuid().ToString("N"), NewsRefreshRequest.Source, NewsRefreshRequest.Title, Kind: NewsJobKinds.RefreshNews), ct);

        async Task<WorkItemProgress> RunRefreshAsync(ITayOsUser user, JobWorker jobWorker, WorkItemProgress job)
        {
            Assert.True(await jobWorker.ClaimAndRunAsync(ct));
            return Assert.IsType<WorkItemProgress>(await user.Jobs.GetByIdAsync(job.Id, ct));
        }

        async Task AssertHiddenAsync(ITayOsUser user)
        {
            Assert.Null(await user.ReadFeedAsync(sample.Id, ct));
            Assert.Equal(rss, Assert.Single(await user.News.Subscriptions.ListAsync(ct)).Id);
            Assert.Equal(rss, Assert.Single(await user.News.Subscriptions.ReadDigestAsync(ct)).SubscriptionId);
        }
    }

    private sealed class RevisionEchoFeed : IFeatureProvider<IFeedFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IFeedFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.Host.Url.AbsoluteUri == "https://feeds.example.test/news.xml")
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
