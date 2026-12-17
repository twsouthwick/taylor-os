using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Accounts.Tests;

[Trait("Category", "Unit")]
public sealed class AccountsTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisconnectedOwnerCanConnectOnlyToConfiguredProviders(bool configured)
    {
        var source = new FakeAccounts(configured ? [new("Outlook", "/fake/connect/outlook"), new("Gmail", "/fake/connect/gmail")] : [], []);
        await using var component = CreateContext(source);

        var tab = Render(component);

        Assert.Contains("No accounts connected.", tab.Markup);
        Assert.Empty(tab.FindAll(".detail-card"));
        if (configured)
        {
            AssertPost(tab, "/fake/connect/outlook", "Connect Outlook");
            AssertPost(tab, "/fake/connect/gmail", "Connect Gmail");
            Assert.Equal(2, tab.FindAll("form").Count);
            Assert.DoesNotContain("No providers are configured", tab.Markup);
        }
        else
        {
            Assert.Empty(tab.FindAll("form"));
            Assert.Contains("No providers are configured", tab.Markup);
        }
    }

    [Fact]
    public async Task ConnectedOwnerCanReconnectAnEnabledAccountAndRemoveEitherAccount()
    {
        var source = new FakeAccounts([new("Gmail", "/fake/connect/gmail")],
            [
                new("Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal"),
                new("Work mail", "Outlook", null, "/fake/remove/work")
            ]);
        await using var component = CreateContext(source);

        var tab = Render(component);

        Assert.Equal(OwnerId, Assert.Single(source.RequestedOwners));
        Assert.Collection(tab.FindAll(".detail-card"),
            card =>
            {
                Assert.Equal("Personal mail", card.QuerySelector("strong")?.TextContent);
                Assert.Equal("Gmail", card.QuerySelector("span")?.TextContent);
                Assert.Equal(2, card.QuerySelectorAll("form").Length);
            },
            card =>
            {
                Assert.Equal("Work mail", card.QuerySelector("strong")?.TextContent);
                Assert.Equal("Outlook", card.QuerySelector("span")?.TextContent);
                Assert.Single(card.QuerySelectorAll("form"));
            });
        AssertPost(tab, "/fake/reconnect/personal", "Reconnect");
        AssertPost(tab, "/fake/remove/personal", "Remove");
        AssertPost(tab, "/fake/remove/work", "Remove");
        AssertPost(tab, "/fake/connect/gmail", "Connect Gmail");
        Assert.DoesNotContain("No accounts connected.", tab.Markup);
    }

    [Theory]
    [InlineData("removed-google", "https://myaccount.google.com/connections")]
    [InlineData("removed-graph", "https://account.live.com/consent/Manage")]
    public async Task RemovalOutcomeDistinguishesLocalRemovalFromRevokingConsent(string outcome, string consentUrl)
    {
        await using var component = CreateContext(new FakeAccounts([], []));

        var status = Render(component, outcome).Find("[role=status]");

        Assert.Contains("No provider data was changed.", status.TextContent);
        Assert.NotNull(status.QuerySelector($"a[href='{consentUrl}']"));
    }

    [Fact]
    public async Task TransientFailureDoesNotLookLikeAListWithNoConnections()
    {
        await using var component = CreateContext(new FakeAccounts([], [], new TimeoutException()));

        var tab = Render(component);

        Assert.Equal("Connected accounts are temporarily unavailable.", tab.Find("[role=status]").TextContent);
        Assert.DoesNotContain("No accounts connected.", tab.Markup);
    }

    [Fact]
    public async Task UnconfiguredCopilotOffersNoGitHubConnection()
    {
        await using var component = CreateContext(new FakeAccounts([], []), new FakeCopilot(new(false, null, false)));

        var tab = Render(component);

        Assert.Contains("Copilot isn't configured for this Taylor OS server.", tab.Markup);
        Assert.Empty(tab.FindAll("form[action^='/fake/github']"));
    }

    [Fact]
    public async Task DisconnectedOwnerCanConnectGitHubAndSeesWhatIsSent()
    {
        var copilot = new FakeCopilot(new(true, null, false));
        await using var component = CreateContext(new FakeAccounts([], []), copilot);

        var tab = Render(component);

        Assert.Equal(OwnerId, Assert.Single(copilot.RequestedOwners));
        AssertPost(tab, "/fake/github/connect", "Connect GitHub");
        Assert.Empty(tab.FindAll("form[action='/fake/github/disconnect']"));
        Assert.Contains(CopilotDisclosure.MailData, tab.Find(".copilot-disclosure").TextContent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectedOwnerCanReconnectOrDisconnectGitHub(bool reconnectRequired)
    {
        await using var component = CreateContext(new FakeAccounts([], []), new FakeCopilot(new(true, "octo-test", reconnectRequired)));

        var tab = Render(component);

        var card = Assert.Single(tab.FindAll(".detail-card"));
        Assert.Equal("octo-test", card.QuerySelector("strong")?.TextContent);
        AssertPost(tab, "/fake/github/connect", "Reconnect GitHub");
        AssertPost(tab, "/fake/github/disconnect", "Disconnect GitHub");
        Assert.Equal(reconnectRequired, card.TextContent.Contains("Reconnect GitHub to run Copilot jobs."));
    }

    [Theory]
    [InlineData("github-connected", "GitHub connected.")]
    [InlineData("github-removed", "GitHub disconnected from Taylor OS.")]
    [InlineData("github-failed", "could not complete the GitHub authorization")]
    public async Task GitHubOutcomesAreReported(string outcome, string message)
    {
        await using var component = CreateContext(new FakeAccounts([], []));

        Assert.Contains(message, Render(component, outcome).Find("[role=status]").TextContent);
    }

    private static BunitContext CreateContext(FakeAccounts source, FakeCopilot? copilot = null)
    {
        var component = new BunitContext();
        component.Services.AddSingleton<IAccountsPaneSource>(source);
        component.Services.AddSingleton<ICopilotAuthorizationPaneSource>(copilot ?? new FakeCopilot(new(false, null, false)));
        component.Services.AddSingleton<IPaneFailures, FakeFailures>();
        component.Services.AddSingleton<AntiforgeryStateProvider, FakeAntiforgeryState>();
        component.Services.AddLogging();
        component.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        return component;
    }

    private static IRenderedComponent<AccountsTab> Render(BunitContext component, string? outcome = null) =>
        component.Render<AccountsTab>(parameters => parameters.Add(t => t.Context, new PaneViewContext([], outcome, default, default)));

    private static void AssertPost(IRenderedComponent<AccountsTab> tab, string action, string label)
    {
        var form = Assert.Single(tab.FindAll($"form[action='{action}']"));
        Assert.Equal("post", form.GetAttribute("method"));
        Assert.Equal(label, form.QuerySelector("button[type=submit]")?.TextContent);
        var token = form.QuerySelector("input[type=hidden][name=__RequestVerificationToken]");
        Assert.Equal("fake-token", token?.GetAttribute("value"));
    }

    private sealed class FakeAccounts(IReadOnlyList<AccountProvider> providers, PaneAccount[] accounts, Exception? failure = null)
        : IAccountsPaneSource
    {
        public IReadOnlyList<AccountProvider> EnabledProviders => providers;
        public List<Guid> RequestedOwners { get; } = [];

        public Task<PaneAccount[]> ListAsync(Guid ownerId, CancellationToken ct)
        {
            RequestedOwners.Add(ownerId);
            return failure is not null ? Task.FromException<PaneAccount[]>(failure) : Task.FromResult(accounts);
        }
    }

    private sealed class FakeCopilot(PaneCopilotAuthorization status) : ICopilotAuthorizationPaneSource
    {
        public string ConnectAction => "/fake/github/connect";
        public string DisconnectAction => "/fake/github/disconnect";
        public List<Guid> RequestedOwners { get; } = [];

        public Task<PaneCopilotAuthorization> GetAsync(Guid ownerId, CancellationToken ct)
        {
            RequestedOwners.Add(ownerId);
            return Task.FromResult(status);
        }
    }

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsSavedDataUnavailable(Exception exception) => false;
    }

    private sealed class FakeAntiforgeryState : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken GetAntiforgeryToken() => new("fake-token", "__RequestVerificationToken");
    }
}
