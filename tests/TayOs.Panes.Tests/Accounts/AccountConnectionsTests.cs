using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Accounts;

[Trait("Category", "Unit")]
public sealed class AccountConnectionsTests
{
    [Fact]
    public async Task AnUnreadableAccountAppearsInConnectionsAsNeedingReconnect()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = UserWithUnreadableAccount(services);
        var providers = new AccountPaneProviders(new Dictionary<string, AccountProvider>());

        // Act
        var rows = await new AccountConnectionGroup(providers).ReadAsync(user, new([], null, default, default), default);

        // Assert
        var row = Assert.Single(rows.Rows);
        Assert.Equal("saved", row.Id);
        Assert.Equal("Needs reconnect", row.Attention?.Label);
    }

    [Fact]
    public async Task AnUnreadableAccountCountsAsConfigured()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = UserWithUnreadableAccount(services);
        var providers = new AccountPaneProviders(new Dictionary<string, AccountProvider>());

        // Act
        var configured = await new AccountsSection(providers).ConfiguredWhen.ReadAsync(
            user, Substitute.For<IPaneFailures>(), NullLogger.Instance, default);

        // Assert
        Assert.True(configured);
    }

    [Fact]
    public async Task ReadsKeyedAccountsAndDistinguishesRecoveryReasons()
    {
        // Arrange
        using var services = new ServiceCollection().BuildServiceProvider();
        var user = new TestCurrentUser(Guid.NewGuid(), services);
        var oauth = new AccountProviderKind("oauth", "OAuth account");
        var credential = new AccountProviderKind("credential", "Server account");
        void AddAccount(string alias, AccountProviderKind kind, bool needsCredentials = false)
        {
            var account = Substitute.For<IConnectedAccount>();
            account.Alias.Returns(alias);
            account.Provider.Returns(kind);
            account.DisplayName.Returns($"{alias} title");
            account.Features.Returns(new FeatureCollection());
            if (needsCredentials)
                account.Features.Set(new AccountCredentialUpdateRequired());
            user.Features.SetKeyed(alias, account);
        }

        AddAccount("mail", oauth);
        AddAccount("server", credential, needsCredentials: true);
        AddAccount("healthy", oauth);
        user.Features.SetKeyed("unavailable", new AccountProviderUnavailable("unavailable", oauth.Id, "Unavailable title",
            MailAccountAccess.Read));
        var group = new AccountConnectionGroup(new(new Dictionary<string, AccountProvider>
        {
            [oauth.Id] = new(oauth.Label, "", [], []),
            [credential.Id] = new(credential.Label, "", [], []) { CredentialFields = [] },
        }));
        var job = new WorkItemProgress("job", "fixture", "Sync", WorkItemStatus.Reconnect, 0, "",
            DateTimeOffset.UnixEpoch, [], [], ConnectionAlias: "mail");

        // Act
        var rows = (await group.ReadAsync(user, new([job], null, default, default), CancellationToken.None))
            .Rows.ToDictionary(row => row.Id);

        // Assert
        Assert.Equal("mail title", rows["mail"].Title);
        Assert.Equal(oauth.Label, rows["mail"].Subtitle);
        Assert.Equal("Reconnect needed", rows["mail"].Attention?.Label);
        Assert.Equal("Update credentials", rows["server"].Attention?.Label);
        Assert.Equal("Provider unavailable", rows["unavailable"].Attention?.Label);
        Assert.Null(rows["healthy"].Attention);
    }

    private static TestCurrentUser UserWithUnreadableAccount(IServiceProvider services)
    {
        var user = new TestCurrentUser(Guid.NewGuid(), services);
        var account = Substitute.For<IConnectedAccount>();
        account.Alias.Returns("saved");
        account.Provider.Returns(new AccountProviderKind("test", "Test account"));
        account.DisplayName.Returns("Saved account");
        account.Features.Returns(new FeatureCollection { [typeof(AccountGrantUnreadable)] = new AccountGrantUnreadable(MailAccountAccess.Read) });
        user.Features.SetKeyed(account.Alias, account);
        return user;
    }
}
