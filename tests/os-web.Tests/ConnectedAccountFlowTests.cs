using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using System.Data.Common;
using System.Security.Claims;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Mail;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class ConnectedAccountFlowTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task TokenRefreshLockBlocksOnlyTheSameOwnersConnectionAndCommitsRefreshedTokens()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var store = test.Alice.AccountStore(ConnectedAccountProviders.Google);
        await using var otherOwner = await test.Services.OpenUserAsync(test.OtherOwnerId);
        var otherStore = otherOwner.AccountStore(ConnectedAccountProviders.Google);
        var (connection, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "refresh-lock-test");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Act
        var (otherConnection, otherOwnersConnection, acquiredAfterRelease) = await AcquireScopesAsync();

        // Assert
        Assert.Null(otherConnection);
        Assert.Null(otherOwnersConnection);
        var saved = Assert.IsType<AccountGrant>(acquiredAfterRelease);
        Assert.Equal(connection, saved.ConnectionId);
        Assert.Equal("rotated-refresh-token", saved.Tokens.RefreshToken);

        async Task<(AccountGrant?, AccountGrant?, AccountGrant?)> AcquireScopesAsync()
        {
            AccountGrant? otherConnection;
            AccountGrant? otherOwnersConnection;
            await using (await store.OpenTokenRefreshAsync(connection, deadline.Token))
            {
                await using var independent = await store.OpenTokenRefreshAsync("another-connection", deadline.Token);
                await using var independentOwner = await otherStore.OpenTokenRefreshAsync(connection, deadline.Token);
                otherConnection = await independent.ReadGrantAsync(deadline.Token);
                otherOwnersConnection = await independentOwner.ReadGrantAsync(deadline.Token);

                using var blocked = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                {
                    await using var duplicate = await store.OpenTokenRefreshAsync(connection, blocked.Token);
                });
            }

            await using (var released = await store.OpenTokenRefreshAsync(connection, deadline.Token))
            {
                var grant = Assert.IsType<AccountGrant>(await released.ReadGrantAsync(deadline.Token));
                await released.SaveAsync(grant, grant.Tokens with { RefreshToken = "rotated-refresh-token" }, deadline.Token);
            }
            return (otherConnection, otherOwnersConnection, await store.GetGrantAsync(connection, deadline.Token));
        }
    }

    [PostgresFact]
    public async Task TenGrantsLoadAndBindInOneReadPerProvider()
    {
        var reads = new AccountReads();
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services => services.AddSingleton<IInterceptor>(reads));
        var providers = test.Alice.ServiceProvider.GetServices<AccountProviderDefinition>().ToArray();
        Assert.Equal(2, providers.Length);
        foreach (var provider in providers)
        {
            for (var i = 0; i < 5; i++)
            {
                await test.ConnectAsync(test.OwnerId, provider.Kind.Id, $"alice-{provider.Kind.Id}-{i}");
            }
            await test.ConnectAsync(test.OtherOwnerId, provider.Kind.Id, $"bob-{provider.Kind.Id}");
        }

        var beforeScope = reads.Count;
        await using var scope = await test.Services.OpenUserAsync(test.OwnerId);
        var user = scope;
        Assert.Equal(10, user.Accounts.Count);
        Assert.All(user.Accounts, account => Assert.StartsWith("alice-", account.DisplayName));
        Assert.Equal(2, reads.Count - beforeScope);

        var priorReads = reads.Count;
        var binder = test.Alice.ServiceProvider.GetRequiredService<IConnectedAccountBinder>();
        foreach (var provider in providers)
        {
            var store = test.Alice.AccountStore(provider.Kind.Id);
            var grants = await store.LoadAllAsync(default);
            Assert.Equal(5, grants.Length);
            foreach (var grant in grants)
            {
                Assert.Equal(provider.Kind.Id, grant.Provider);
                Assert.Equal($"synthetic-access-{grant.ProviderAccountId}", grant.Tokens.AccessToken);
                var account = Assert.IsAssignableFrom<IConnectedAccount>(await binder.BindAsync(user, grant,
                    user.Changes.Watch(ChangeTopic.Account(grant.ConnectionId)), default));
                Assert.Equal(grant.ConnectionId, account.Alias);
                Assert.StartsWith("alice-", account.DisplayName);
            }
        }
        Assert.Equal(2, reads.Count - priorReads);
    }

    private sealed class AccountReads : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("account_connections", StringComparison.Ordinal))
                Count++;
            return ValueTask.FromResult(result);
        }
    }

    [PostgresFact]
    public async Task HostedOAuthReplacesAnUnreadableGrantInPlaceWithoutReplacingTheOwnerSignIn()
    {
        // Arrange
        await using var database = await postgres.CreateAppMigratedAsync(includeAccounts: true);
        var clock = new FakeTimeProvider();
        var factory = database.CreateAccountContextFactory();
        var ownerId = await new AppUserStore(factory, clock).ResolveAsync("https://login.example.test", "alice", null, default);
        var protection = new EphemeralDataProtectionProvider();
        var changes = new OwnerChanges(clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<OwnerChanges>.Instance);
        var contexts = new OwnerContexts(factory);
        var jobLifecycle = new UserJobStateStore(contexts.User(ownerId), new ProtectedJobData(protection));
        var store = await OpenStoreAsync(protection);
        await using var host = await ConnectedAccountTestHost.StartAsync(
            owner => owner == ownerId ? store : throw new InvalidOperationException("Only the signed-in owner has a store."),
            clock, inMemory: false);
        using var browser = await host.SignInAsync(ownerId);
        var mailbox = host.Provider.Seed(ownerId, "provider-subject", "synthetic@example.test");
        const string connect = "/auth/accounts/google/connect";
        var start = await host.BeginAsync(browser, connect);
        var connectedOutcome = await browser.CallbackAsync(host.Authorize(start, mailbox, "initial"));
        var connected = Assert.Single(await store.LoadAllAsync(default));
        var initial = Assert.IsType<AccountGrant>(await store.GetGrantAsync(connected.ConnectionId, default));

        store = await OpenStoreAsync(new EphemeralDataProtectionProvider());
        var unreadable = Assert.Single(await store.LoadAllAsync(default));
        var reconnect = $"/auth/accounts/google/reconnect/{connected.ConnectionId}";
        start = await host.BeginAsync(browser, reconnect, CalendarAccountAccess.Read);

        // Act
        var reconnectedOutcome = await browser.CallbackAsync(host.Authorize(start, mailbox, "new"));

        // Assert
        Assert.Equal("/connections/accounts?accounts=connected", connectedOutcome);
        Assert.Equal("provider-subject", initial.ProviderAccountId);
        Assert.Equal("synthetic-refresh-initial", initial.Tokens.RefreshToken);
        Assert.Equal(MailAccountAccess.Read | MailAccountAccess.Write | CalendarAccountAccess.Read
            | TasksAccountAccess.Read | TasksAccountAccess.Write, initial.Access);
        Assert.True(unreadable.IsUnreadable);
        Assert.Equal(connected.ConnectionId, unreadable.ConnectionId);
        Assert.Equal(connected.Revision, unreadable.Revision);
        Assert.Equal(connected.Access, unreadable.Access);
        Assert.Null(unreadable.ProviderRow);
        Assert.Equal("/connections/accounts?accounts=reconnected", reconnectedOutcome);
        var renewed = Assert.IsType<AccountGrant>(await store.GetGrantAsync(connected.ConnectionId, default));
        Assert.False(renewed.IsUnreadable);
        Assert.NotEqual(initial.Revision, renewed.Revision);
        Assert.Equal("synthetic-refresh-new", renewed.Tokens.RefreshToken);
        Assert.Equal(CalendarAccountAccess.Read, renewed.Access);
        Assert.Equal(browser.Session.SessionId, (await browser.ReadSessionAsync()).SessionId);

        var remove = $"/auth/accounts/remove/{connected.ConnectionId}";
        await AssertAccountFormsAsync(host.Settings, store, ownerId, changes, connect, reconnect, remove);
        using var removed = await browser.PostAsync(remove);
        Assert.Equal("/connections/accounts?accounts=removed-google", removed.Headers.Location?.OriginalString);
        Assert.Empty(await store.LoadAllAsync(default));
        Assert.Equal(2, host.Provider.ExchangeAttempts);
        Assert.Empty(host.Provider.AttemptedWrites);

        Task<IProviderAccountStore> OpenStoreAsync(IDataProtectionProvider keys) =>
            PostgresTestDatabase.CreateAccountStoreAsync(ConnectedAccountProviders.Google, ownerId,
                contexts.For(ownerId), keys, clock, changes, jobLifecycle);
    }

    private static async Task AssertAccountFormsAsync(ConnectedAccountSettings settings, IProviderAccountStore store,
        Guid ownerId, OwnerChanges changes, string connect, string reconnect, string remove)
    {
        await using var component = new BunitContext();
        component.JSInterop.Mode = JSRuntimeMode.Loose;
        component.Services.AddSingleton(store);
        component.Services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        component.Services.AddSharedPaneInputs().AddAccountsPaneInputs();
        // As in Program.cs, the providers declare the scopes their features use.
        component.Services.AddTestMicrosoft();
        component.Services.AddTestGoogle();
        var user = TestUsers.Features(ownerId, await TestAccountResolver.BindAllAsync(store));
        user.Features.Set<IUserChanges>(new OwnerUserChanges(ownerId, changes));
        component.Services.AddCascadingValue(_ => user);
        component.Services.AddSingleton(settings);
        component.Services.AddSingleton<AntiforgeryStateProvider, StubAntiforgeryState>();
        component.Services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        component.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, ownerId.ToString()));
        await new AccountsPaneInputs.Link().BindAsync(user, component.Services);
        var context = new PaneViewContext([], "removed-google", default, default)
        {
            AccountSetup = AccountSetupContext.Read(new PaneRoutes([new TayOs.Components.Panes.Settings.ConnectionsPaneView()]), null, null)
        };
        var tab = component.Render<AccountsTab>(parameters => parameters.Add(t => t.Title, "Accounts").Add(t => t.Context, context)
            .AddCascadingValue(new PaneNavigation(AccountSetupLinks.Destination, default)));
        tab.WaitForAssertion(() =>
        {
            Assert.NotNull(tab.Find($"form[action='{connect}']"));
            Assert.Single(tab.FindAll($"form[action='{reconnect}']"));
            Assert.NotNull(tab.Find($"form[action='{connect}'] input[name='access.mail.read'][value='mail.write'][checked]"));
            Assert.NotNull(tab.Find($"form[action='{connect}'] input[name='access.calendar.read'][value='calendar.read'][checked]"));
            Assert.NotNull(tab.Find($"form[action='{reconnect}'] input[name='access.mail.read'][value='0'][checked]"));
            Assert.NotNull(tab.Find($"form[action='{reconnect}'] input[name='access.calendar.read'][value='calendar.read'][checked]"));
            Assert.Empty(tab.FindAll($"form[action='{remove}']"));
            Assert.Equal(2, tab.FindAll("input[name='__RequestVerificationToken']").Count);
            Assert.Contains("revoke consent", tab.Find(".accounts-outcome").TextContent, StringComparison.OrdinalIgnoreCase);
        });
        await tab.Find("button[aria-label^='Remove account ']").ClickAsync(new());
        Assert.NotNull(tab.WaitForElement($"form[action='{remove}'] input[name='__RequestVerificationToken']"));
    }

    private sealed class StubAntiforgeryState : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken GetAntiforgeryToken() => new("synthetic-token", "__RequestVerificationToken");
    }
}
