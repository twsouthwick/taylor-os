using AngleSharp.Html.Parser;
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
        AccountGrant? otherConnection;
        AccountGrant? otherOwnersConnection;
        Exception? timeout;
        await using (await store.OpenTokenRefreshAsync(connection, deadline.Token))
        {
            await using var independent = await store.OpenTokenRefreshAsync("another-connection", deadline.Token);
            await using var independentOwner = await otherStore.OpenTokenRefreshAsync(connection, deadline.Token);
            otherConnection = await independent.ReadGrantAsync(deadline.Token);
            otherOwnersConnection = await independentOwner.ReadGrantAsync(deadline.Token);

            using var blocked = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            timeout = await Record.ExceptionAsync(async () =>
            {
                await using var duplicate = await store.OpenTokenRefreshAsync(connection, blocked.Token);
            });
        }

        AccountGrant? releasedGrant;
        await using (var released = await store.OpenTokenRefreshAsync(connection, deadline.Token))
        {
            releasedGrant = await released.ReadGrantAsync(deadline.Token);
            if (releasedGrant is not null)
                await released.SaveAsync(releasedGrant, releasedGrant.Tokens with { RefreshToken = "rotated-refresh-token" }, deadline.Token);
        }
        var acquiredAfterRelease = await store.GetGrantAsync(connection, deadline.Token);

        // Assert
        Assert.Null(otherConnection);
        Assert.Null(otherOwnersConnection);
        Assert.IsAssignableFrom<OperationCanceledException>(timeout);
        Assert.IsType<AccountGrant>(releasedGrant);
        var saved = Assert.IsType<AccountGrant>(acquiredAfterRelease);
        Assert.Equal(connection, saved.ConnectionId);
        Assert.Equal("rotated-refresh-token", saved.Tokens.RefreshToken);
    }

    [PostgresFact]
    public async Task TenGrantsLoadAndBindInOneReadPerProvider()
    {
        // Arrange
        var reads = new AccountReads();
        await using var test = await InboxDatabaseTest.CreateAsync(postgres, services => services.AddSingleton<IInterceptor>(reads));
        var providers = test.Alice.ServiceProvider.GetServices<AccountProviderDefinition>().ToArray();
        var binder = test.Alice.ServiceProvider.GetRequiredService<IConnectedAccountBinder>();
        foreach (var provider in providers)
        {
            for (var i = 0; i < 5; i++)
            {
                await test.ConnectAsync(test.OwnerId, provider.Kind.Id, $"alice-{provider.Kind.Id}-{i}");
            }
            await test.ConnectAsync(test.OtherOwnerId, provider.Kind.Id, $"bob-{provider.Kind.Id}");
        }

        // Act
        var beforeScope = reads.Count;
        await using var user = await test.Services.OpenUserAsync(test.OwnerId);
        var accounts = user.Accounts.ToArray();
        var scopeReads = reads.Count - beforeScope;

        var priorReads = reads.Count;
        var loads = new List<(string Provider, List<(AccountGrant Grant, IConnectedAccount? Account)> Bindings)>();
        foreach (var provider in providers)
        {
            var store = test.Alice.AccountStore(provider.Kind.Id);
            var grants = await store.LoadAllAsync(default);
            var bindings = new List<(AccountGrant, IConnectedAccount?)>();
            foreach (var grant in grants)
            {
                var account = await binder.BindAsync(user, grant,
                    user.Changes.Watch(ChangeTopic.Account(grant.ConnectionId)), default);
                bindings.Add((grant, account));
            }
            loads.Add((provider.Kind.Id, bindings));
        }
        var providerReads = reads.Count - priorReads;

        // Assert
        Assert.Equal(2, providers.Length);
        Assert.Equal(10, accounts.Length);
        Assert.All(accounts, account => Assert.StartsWith("alice-", account.DisplayName));
        Assert.Equal(2, scopeReads);
        Assert.All(loads, load =>
        {
            Assert.Equal(5, load.Bindings.Count);
            Assert.All(load.Bindings, binding =>
            {
                Assert.Equal(load.Provider, binding.Grant.Provider);
                Assert.Equal($"synthetic-access-{binding.Grant.ProviderAccountId}", binding.Grant.Tokens.AccessToken);
                var account = Assert.IsAssignableFrom<IConnectedAccount>(binding.Account);
                Assert.Equal(binding.Grant.ConnectionId, account.Alias);
                Assert.StartsWith("alice-", account.DisplayName);
            });
        });
        Assert.Equal(2, providerReads);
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
        var connectedGrants = await store.LoadAllAsync(default);
        var connected = connectedGrants.Single();
        var initial = await store.GetGrantAsync(connected.ConnectionId, default);

        store = await OpenStoreAsync(new EphemeralDataProtectionProvider());
        var unreadableGrants = await store.LoadAllAsync(default);
        var reconnect = $"/auth/accounts/google/reconnect/{connected.ConnectionId}";
        var remove = $"/auth/accounts/remove/{connected.ConnectionId}";
        start = await host.BeginAsync(browser, reconnect, CalendarAccountAccess.Read);

        // Act
        var reconnectedOutcome = await browser.CallbackAsync(host.Authorize(start, mailbox, "new"));
        var renewedGrant = await store.GetGrantAsync(connected.ConnectionId, default);
        var session = await browser.ReadSessionAsync();
        var (accountForms, removeConfirmation) = await ReadAccountFormsAsync(host.Settings, store, ownerId, changes, reconnect, remove);
        using var removed = await browser.PostAsync(remove);
        var remaining = await store.LoadAllAsync(default);

        // Assert
        Assert.Equal("/connections/accounts?accounts=connected", connectedOutcome);
        Assert.Single(connectedGrants);
        var original = Assert.IsType<AccountGrant>(initial);
        Assert.Equal("provider-subject", original.ProviderAccountId);
        Assert.Equal("synthetic-refresh-initial", original.Tokens.RefreshToken);
        Assert.Equal(MailAccountAccess.Read | MailAccountAccess.Write | CalendarAccountAccess.Read
            | TasksAccountAccess.Read | TasksAccountAccess.Write, original.Access);
        var unreadable = Assert.Single(unreadableGrants);
        Assert.True(unreadable.IsUnreadable);
        Assert.Equal(connected.ConnectionId, unreadable.ConnectionId);
        Assert.Equal(connected.Revision, unreadable.Revision);
        Assert.Equal(connected.Access, unreadable.Access);
        Assert.Null(unreadable.ProviderRow);
        Assert.Equal("/connections/accounts?accounts=reconnected", reconnectedOutcome);
        var renewed = Assert.IsType<AccountGrant>(renewedGrant);
        Assert.False(renewed.IsUnreadable);
        Assert.NotEqual(original.Revision, renewed.Revision);
        Assert.Equal("synthetic-refresh-new", renewed.Tokens.RefreshToken);
        Assert.Equal(CalendarAccountAccess.Read, renewed.Access);
        Assert.Equal(browser.Session.SessionId, session.SessionId);

        var parser = new HtmlParser();
        var forms = parser.ParseDocument(accountForms);
        Assert.NotNull(forms.QuerySelector($"form[action='{connect}']"));
        Assert.Single(forms.QuerySelectorAll($"form[action='{reconnect}']"));
        Assert.NotNull(forms.QuerySelector($"form[action='{connect}'] input[name='access.mail.read'][value='mail.write'][checked]"));
        Assert.NotNull(forms.QuerySelector($"form[action='{connect}'] input[name='access.calendar.read'][value='calendar.read'][checked]"));
        Assert.NotNull(forms.QuerySelector($"form[action='{reconnect}'] input[name='access.mail.read'][value='0'][checked]"));
        Assert.NotNull(forms.QuerySelector($"form[action='{reconnect}'] input[name='access.calendar.read'][value='calendar.read'][checked]"));
        Assert.Empty(forms.QuerySelectorAll($"form[action='{remove}']"));
        Assert.Equal(2, forms.QuerySelectorAll("input[name='__RequestVerificationToken']").Length);
        Assert.Contains("revoke consent", forms.QuerySelector(".accounts-outcome")!.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(parser.ParseDocument(removeConfirmation)
            .QuerySelector($"form[action='{remove}'] input[name='__RequestVerificationToken']"));
        Assert.Equal("/connections/accounts?accounts=removed-google", removed.Headers.Location?.OriginalString);
        Assert.Empty(remaining);
        Assert.Equal(2, host.Provider.ExchangeAttempts);
        Assert.Empty(host.Provider.AttemptedWrites);

        Task<IProviderAccountStore> OpenStoreAsync(IDataProtectionProvider keys) =>
            PostgresTestDatabase.CreateAccountStoreAsync(ConnectedAccountProviders.Google, ownerId,
                contexts.For(ownerId), keys, clock, changes, jobLifecycle);
    }

    private static async Task<(string Forms, string RemoveConfirmation)> ReadAccountFormsAsync(ConnectedAccountSettings settings,
        IProviderAccountStore store, Guid ownerId, OwnerChanges changes, string reconnect, string remove)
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
        tab.WaitForElement($"form[action='{reconnect}']");
        var forms = tab.Markup;
        await tab.Find("button[aria-label^='Remove account ']").ClickAsync(new());
        tab.WaitForElement($"form[action='{remove}'] input[name='__RequestVerificationToken']");
        return (forms, tab.Markup);
    }

    private sealed class StubAntiforgeryState : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken GetAntiforgeryToken() => new("synthetic-token", "__RequestVerificationToken");
    }
}
