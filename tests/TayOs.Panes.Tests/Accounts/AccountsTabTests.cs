using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Accounts;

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
        Assert.Empty(tab.FindAll(".account-card"));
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

        Assert.Equal(1, source.Requests);
        Assert.Collection(tab.FindAll(".account-card"),
            card =>
            {
                Assert.Equal("Personal mail", card.QuerySelector(".account-card__name")?.TextContent);
                Assert.Equal("Gmail", card.QuerySelector(".account-card__provider")?.TextContent);
                Assert.Equal(["Mail", "Cleanup off"], Chips(card));
                Assert.Equal(2, card.QuerySelectorAll("form").Length);
            },
            card =>
            {
                Assert.Equal("Work mail", card.QuerySelector(".account-card__name")?.TextContent);
                Assert.Equal(["Mail", "Cleanup off"], Chips(card));
                Assert.Single(card.QuerySelectorAll("form"));
            });
        AssertPost(tab, "/fake/reconnect/personal", "Reconnect");
        AssertPost(tab, "/fake/remove/personal", "Remove");
        AssertPost(tab, "/fake/remove/work", "Remove");
        AssertPost(tab, "/fake/connect/gmail", "Connect Gmail");
        Assert.DoesNotContain("No accounts connected.", tab.Markup);
    }

    [Fact]
    public async Task CleanupIsAnExplicitPerAccountScopeUpgrade()
    {
        var source = new FakeAccounts([],
            [
                new("Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal", "/fake/enable-cleanup/personal"),
                new("Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work", "/fake/enable-cleanup/work", CleanupEnabled: true)
            ]);
        await using var component = CreateContext(source);

        var tab = Render(component, "cleanup-enabled");

        Assert.Contains("gmail.modify", tab.Find(".cleanup-scope").TextContent);
        AssertPost(tab, "/fake/enable-cleanup/personal", "Enable cleanup");
        Assert.Empty(tab.FindAll("form[action='/fake/enable-cleanup/work']"));
        Assert.Equal(["Mail", "Cleanup on"], Chips(tab.FindAll(".account-card")[1]));
        Assert.Contains("never sends or permanently deletes mail", tab.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task AnAccountWithoutCalendarAccessOffersOneReconnectThatEnablesCalendar()
    {
        var source = new FakeAccounts([],
            [
                new("Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal",
                    EnableCalendarAction: "/fake/enable-calendar/personal", ReconnectMailOnlyAction: "/fake/reconnect-mail/personal"),
                new("Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work", CalendarEnabled: true)
            ]);
        await using var component = CreateContext(source);

        var tab = Render(component);

        var cards = tab.FindAll(".account-card");
        Assert.Equal(["Mail", "Cleanup off"], Chips(cards[0]));
        Assert.Contains("Calendar isn't enabled", cards[0].QuerySelector("[role=status]")?.TextContent);
        AssertPost(tab, "/fake/enable-calendar/personal", "Reconnect to enable calendar");
        // Owners who can't grant calendar access can still renew mail.
        AssertPost(tab, "/fake/reconnect-mail/personal", "Reconnect mail only");
        Assert.Empty(tab.FindAll("form[action='/fake/reconnect/personal']"));
        Assert.Equal(["Mail and calendar", "Cleanup off"], Chips(cards[1]));
        Assert.Null(cards[1].QuerySelector("[role=status]"));
        AssertPost(tab, "/fake/reconnect/work", "Reconnect");
        Assert.Empty(cards[1].QuerySelectorAll("form[action*='reconnect-mail']"));
    }

    [Fact]
    public async Task ProvidersWithOptionalScopesOfferAMailOnlyConnection()
    {
        await using var component = CreateContext(new FakeAccounts(
            [new("Outlook", "/fake/connect/graph", "/fake/connect-mail/graph"), new("Gmail", "/fake/connect/google")], []));

        var tab = Render(component);

        AssertPost(tab, "/fake/connect/graph", "Connect Outlook");
        AssertPost(tab, "/fake/connect-mail/graph", "Connect Outlook (mail only)");
        AssertPost(tab, "/fake/connect/google", "Connect Gmail");
        Assert.DoesNotContain("Connect Gmail (mail only)", tab.Markup);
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

        Assert.Equal("Connected accounts are temporarily unavailable.", tab.Find("[data-state=unavailable][role=status]").TextContent.Trim());
        Assert.DoesNotContain("No accounts connected.", tab.Markup);
    }

    private static string[] Chips(AngleSharp.Dom.IElement card) =>
        [.. card.QuerySelectorAll(".account-card__chips > *").Select(chip => chip.TextContent.Trim())];

    [Fact]
    public async Task ReloadsWhenTheOwnersAccountsChange()
    {
        var source = new FakeAccounts([], []);
        var changes = new FakeOwnerChanges(OwnerId);
        await using var component = CreateContext(source);
        component.Services.AddSingleton<IOwnerChanges>(changes);
        var tab = Render(component, owner: OwnerId);
        var about = tab.FindComponent<AccountsAbout>().Instance;

        await tab.InvokeAsync(() => changes.Publish(OwnerId, MailChangeTopics.Inbox("personal")));
        await tab.InvokeAsync(() => changes.Publish(Guid.NewGuid(), ChangeTopic.Account("personal")));
        Assert.Equal(1, source.Requests);

        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Account("personal")));
        Assert.Equal(2, source.Requests);
        Assert.Same(about, tab.FindComponent<AccountsAbout>().Instance);
    }

    [Fact]
    public async Task AnOlderReadFinishingLastDoesNotReplaceANewerOne()
    {
        var initial = new TaskCompletionSource<PaneAccount[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new QueuedAccounts(initial.Task, Task.FromResult<PaneAccount[]>([new("Work", "Outlook", null, "/remove")]));
        var changes = new FakeOwnerChanges(OwnerId);
        await using var component = new BunitContext();
        component.Services.AddSingleton<IAccountsPaneSource>(source);
        component.Services.AddSingleton<IPaneFailures, FakeFailures>();
        component.Services.AddSingleton<AntiforgeryStateProvider, FakeAntiforgeryState>();
        component.Services.AddSingleton<IOwnerChanges>(changes);
        component.Services.AddLogging();
        component.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        var tab = Render(component, owner: OwnerId);
        Assert.Equal("Loading connected accounts…", tab.Find("[data-state=loading-accounts][role=status]").TextContent.Trim());

        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Account("work")));
        tab.WaitForAssertion(() => Assert.Contains("Work", tab.Find(".account-card").TextContent));
        Assert.Empty(tab.FindAll("[data-state=loading-accounts]"));
        await tab.InvokeAsync(() => initial.SetResult([]));

        Assert.Single(tab.FindAll(".account-card"));
    }

    [Fact]
    public async Task DisposingThePaneCancelsItsPendingAccountRead()
    {
        var source = new PendingAccounts();
        await using var component = CreateContext(source);
        Render(component);

        Assert.False(source.Token.IsCancellationRequested);
        await component.DisposeComponentsAsync();
        Assert.True(source.Token.IsCancellationRequested);
    }

    internal static BunitContext CreateContext(IAccountsPaneSource source)
    {
        var component = new BunitContext();
        component.Services.AddSingleton<IAccountsPaneSource>(source);
        component.Services.AddSingleton<IPaneFailures, FakeFailures>();
        component.Services.AddSingleton<AntiforgeryStateProvider, FakeAntiforgeryState>();
        component.Services.AddLogging();
        component.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        return component;
    }

    internal static IRenderedComponent<AccountsTab> Render(BunitContext component, string? outcome = null, Guid? owner = null) =>
        component.Render<AccountsTab>(parameters => parameters.Add(t => t.Title, "Accounts")
            .Add(t => t.Context, new PaneViewContext([], outcome, default, default, OwnerId: owner)));

    internal static void AssertPost<T>(IRenderedComponent<T> tab, string action, string label) where T : Microsoft.AspNetCore.Components.IComponent
    {
        var form = Assert.Single(tab.FindAll($"form[action='{action}']"));
        Assert.Equal("post", form.GetAttribute("method"));
        Assert.Equal(label, form.QuerySelector("button[type=submit]")?.TextContent);
        var token = form.QuerySelector("input[type=hidden][name=__RequestVerificationToken]");
        Assert.Equal("fake-token", token?.GetAttribute("value"));
    }

    internal sealed class FakeAccounts(IReadOnlyList<AccountProvider> providers, PaneAccount[] accounts, Exception? failure = null)
        : IAccountsPaneSource
    {
        public IReadOnlyList<AccountProvider> EnabledProviders => providers;
        public int Requests { get; private set; }

        public Task<PaneAccount[]> ListAsync(CancellationToken ct)
        {
            Requests++;
            return failure is not null ? Task.FromException<PaneAccount[]>(failure) : Task.FromResult(accounts);
        }
    }

    private sealed class QueuedAccounts(params Task<PaneAccount[]>[] reads) : IAccountsPaneSource
    {
        private readonly Queue<Task<PaneAccount[]>> _reads = new(reads);
        public IReadOnlyList<AccountProvider> EnabledProviders => [];
        public Task<PaneAccount[]> ListAsync(CancellationToken ct) => _reads.Dequeue();
    }

    private sealed class PendingAccounts : IAccountsPaneSource
    {
        public IReadOnlyList<AccountProvider> EnabledProviders => [];
        public CancellationToken Token { get; private set; }

        public async Task<PaneAccount[]> ListAsync(CancellationToken ct)
        {
            Token = ct;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return [];
        }
    }

    internal sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsSavedDataUnavailable(Exception exception) => false;
    }

    internal sealed class FakeAntiforgeryState : AntiforgeryStateProvider
    {
        public override AntiforgeryRequestToken GetAntiforgeryToken() => new("fake-token", "__RequestVerificationToken");
    }
}
