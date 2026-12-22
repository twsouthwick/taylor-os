using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Hosting;
using System.Security.Claims;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Mail;
using TayOs.Data;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class ConnectedAccountFlowTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task AccessMigrationPreservesLegacyGrantsAndMatchesCleanupByOwnerAndAlias()
    {
        await using var database = await postgres.CreateEmptyAsync();
        var factory = database.CreateContextFactory();
        await using var db = await factory.CreateDbContextAsync();
        var migrator = db.GetService<IMigrator>();
        var migrations = db.Database.GetMigrations().ToArray();
        var accessMigration = Assert.Single(migrations, id => id.EndsWith("_StoreConnectedAccountAccess", StringComparison.Ordinal));
        var previous = migrations.TakeWhile(id => id != accessMigration).Last();
        // Build the legacy schema from the old migrations, without reverting an existing database.
        await migrator.MigrateAsync(previous);

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton(factory).AddDatabaseMigrator();
        builder.TayOs.AddMail();
        await using var services = builder.Services.BuildServiceProvider();
        await using var mail = await services.GetServices<IDatabaseMigration>().Single(migration => migration.Name == "mail")
            .CreateContextAsync(default);
        await mail.Database.MigrateAsync();

        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var revision = Guid.NewGuid();
        byte[] tokens = [1, 2, 3];
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO owners ("Id", "CreatedAtUtc") VALUES ({owner}, now()), ({other}, now());
            INSERT INTO account_connections ("OwnerId", "Alias", "Provider", "CreatedAtUtc") VALUES
                ({owner}, 'shared', 'graph', now()),
                ({other}, 'shared', 'google', now()),
                ({owner}, 'other', 'google', now());
            INSERT INTO connected_accounts ("OwnerId", "Provider", "ProviderAccountId", "ConnectionId", "Revision", "ProtectedTokens", "Capabilities") VALUES
                ({owner}, 'graph', 'graph-subject', 'shared', {revision}, {tokens}, 3),
                ({other}, 'google', 'google-subject', 'shared', {revision}, {tokens}, 3),
                ({owner}, 'google', 'mail-subject', 'other', {revision}, {tokens}, 1);
            INSERT INTO mail.settings ("OwnerId", "ConnectionAlias", "CleanupEnabled") VALUES
                ({owner}, 'shared', true), ({other}, 'shared', false);
            """);

        await PostgresTestDatabase.ApplyMigrationsAsync(factory);

        var grants = await db.ConnectedAccounts.IgnoreQueryFilters().OrderBy(account => account.ProviderAccountId).ToArrayAsync();
        Assert.Equal([ConnectedAccountAccess.MailRead | ConnectedAccountAccess.CalendarRead, ConnectedAccountAccess.All,
            ConnectedAccountAccess.MailRead], grants.Select(account => account.Access));
        Assert.All(grants, account =>
        {
            Assert.Equal(revision, account.Revision);
            Assert.Equal(tokens, account.ProtectedTokens);
        });
    }

    [PostgresFact]
    public async Task HostedOAuthConnectsReconnectsAndRemovesAccountWithoutReplacingSignIn()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var clock = new FakeTimeProvider();
        var factory = database.CreateContextFactory();
        var ownerId = await new AppUserStore(factory, clock).ResolveAsync("https://login.example.test", "alice", null, default);
        var protection = new EphemeralDataProtectionProvider();
        var changes = new OwnerChanges(clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var contexts = new OwnerContexts(factory);
        ConnectedAccountStore storeFor(Guid owner)
        {
            var jobStore = new PostgresJobStateStore(contexts.For(owner), new ProtectedJobData(protection));
            return new(contexts.For(owner), TestUsers.User(owner), protection, clock, changes, jobStore, jobStore);
        }
        var store = storeFor(ownerId);
        await using var host = await ConnectedAccountTestHost.StartAsync(storeFor, clock, inMemory: false);
        using var browser = await host.SignInAsync(ownerId);
        var mailbox = host.Provider.Seed(ownerId, "provider-subject", "synthetic@example.test");
        const string connect = "/auth/accounts/google/connect";
        var start = await host.BeginAsync(browser, connect);
        Assert.Equal("/?accounts=connected", await browser.CallbackAsync(host.Authorize(start, mailbox, "initial")));
        var connected = Assert.Single(await store.ListAsync(default));
        var initial = Assert.IsType<AccountGrant>(await store.GetGrantAsync(connected.Id, default));
        Assert.Equal("provider-subject", initial.ProviderAccountId);
        Assert.Equal("synthetic-refresh-initial", initial.Tokens.RefreshToken);
        Assert.Equal(ConnectedAccountAccess.MailRead | ConnectedAccountAccess.MailWrite | ConnectedAccountAccess.CalendarRead, initial.Access);

        var reconnect = $"/auth/accounts/google/reconnect/{connected.Id}";
        start = await host.BeginAsync(browser, reconnect, ConnectedAccountAccess.CalendarRead);
        Assert.Equal("/?accounts=reconnected", await browser.CallbackAsync(host.Authorize(start, mailbox, "new")));
        var renewed = Assert.IsType<AccountGrant>(await store.GetGrantAsync(connected.Id, default));
        Assert.NotEqual(initial.Revision, renewed.Revision);
        Assert.Equal("synthetic-refresh-new", renewed.Tokens.RefreshToken);
        Assert.Equal(ConnectedAccountAccess.CalendarRead, renewed.Access);
        Assert.Equal(browser.Session.SessionId, (await browser.ReadSessionAsync()).SessionId);

        await AssertAccountFormsAsync(host.Settings, store, ownerId, connect, reconnect);
        using var removed = await browser.PostAsync($"/auth/accounts/remove/{connected.Id}");
        Assert.Equal("/?accounts=removed-google", removed.Headers.Location?.OriginalString);
        Assert.Empty(await store.ListAsync(default));
        Assert.Equal(2, host.Provider.ExchangeAttempts);
        Assert.Empty(host.Provider.AttemptedWrites);
    }

    private static async Task AssertAccountFormsAsync(ConnectedAccountSettings settings, IConnectedAccountStore store,
        Guid ownerId, string connect, string reconnect)
    {
        await using var component = new BunitContext();
        component.JSInterop.Mode = JSRuntimeMode.Loose;
        component.Services.AddSingleton(store);
        component.Services.AddSharedPaneInputs().AddAccountsPaneInputs();
        // As in Program.cs, the providers declare the scopes their features use.
        component.Services.AddTestMicrosoft();
        component.Services.AddTestGoogle();
        component.Services.AddTestUserFeatures(ownerId, TestAccountResolver.Create(store, (_, _) => { }));
        component.Services.AddSingleton(settings);
        component.Services.AddSingleton<AntiforgeryStateProvider, StubAntiforgeryState>();
        component.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        component.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, ownerId.ToString()));
        var context = new PaneViewContext([], "removed-google", default, default);
        var tab = component.Render<AccountsTab>(parameters => parameters.Add(t => t.Title, "Accounts").Add(t => t.Context, context));
        tab.WaitForAssertion(() =>
        {
            Assert.NotNull(tab.Find($"form[action='{connect}']"));
            Assert.Single(tab.FindAll($"form[action='{reconnect}']"));
            Assert.Equal(3, tab.FindAll($"form[action='{connect}'] input[name='access'][checked]").Count);
            Assert.Single(tab.FindAll($"form[action='{reconnect}'] input[name='access'][checked][value='2']"));
            Assert.Single(tab.FindAll($"form[action='{reconnect}'] input[name='access'][checked]"));
            Assert.Equal(3, tab.FindAll("input[name='__RequestVerificationToken']").Count);
            Assert.Contains("revoke consent", tab.Find("[role=status]").TextContent, StringComparison.OrdinalIgnoreCase);
        });
    }

    private sealed class StubAntiforgeryState : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken GetAntiforgeryToken() => new("synthetic-token", "__RequestVerificationToken");
    }
}
