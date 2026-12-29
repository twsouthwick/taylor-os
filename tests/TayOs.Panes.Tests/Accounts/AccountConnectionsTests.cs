using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task ReadsKeyedAccountsAndDistinguishesRecoveryReasons()
    {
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
            ConnectedAccountAccess.MailRead));
        var group = new AccountConnectionGroup(new(new Dictionary<string, AccountProvider>
        {
            [oauth.Id] = new(oauth.Label, "", [], []),
            [credential.Id] = new(credential.Label, "", [], []) { CredentialFields = [] },
        }));
        var job = new WorkItemProgress("job", "fixture", "Sync", WorkItemStatus.Reconnect, 0, "",
            DateTimeOffset.UnixEpoch, [], [], ConnectionAlias: "mail");

        var rows = (await group.ReadAsync(user, new([job], null, default, default), CancellationToken.None))
            .Rows.ToDictionary(row => row.Id);

        Assert.Equal("mail title", rows["mail"].Title);
        Assert.Equal(oauth.Label, rows["mail"].Subtitle);
        Assert.Equal("Reconnect needed", rows["mail"].Attention?.Label);
        Assert.Equal("Update credentials", rows["server"].Attention?.Label);
        Assert.Equal("Provider unavailable", rows["unavailable"].Attention?.Label);
        Assert.Null(rows["healthy"].Attention);
    }
}
