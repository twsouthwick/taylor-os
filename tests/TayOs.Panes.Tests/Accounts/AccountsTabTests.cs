using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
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
    internal static readonly AccountProvider Outlook = new("Outlook", "/fake/connect/outlook",
        [new(ConnectedAccountAccess.MailRead, ["Mail.Read"]), new(ConnectedAccountAccess.MailWrite, ["Mail.ReadWrite"]),
         new(ConnectedAccountAccess.CalendarRead, ["Calendars.Read"]), new(ConnectedAccountAccess.CalendarWrite, ["Calendars.ReadWrite"])],
        ["openid", "profile", "email", "offline_access"]);
    internal static readonly AccountProvider Gmail = new("Gmail", "/fake/connect/gmail",
        [new(ConnectedAccountAccess.MailRead, ["https://www.googleapis.com/auth/gmail.readonly"]),
         new(ConnectedAccountAccess.MailWrite, ["https://www.googleapis.com/auth/gmail.modify"]),
         new(ConnectedAccountAccess.CalendarRead, ["https://www.googleapis.com/auth/calendar.readonly"])],
        ["openid", "profile", "email"], "https://myaccount.google.com/connections");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisconnectedOwnerCanConnectOnlyToConfiguredProviders(bool configured)
    {
        var source = new FakeAccounts(configured ? [Outlook, Gmail] : [], []);
        await using var component = CreateContext(source);

        var tab = Render(component);

        Assert.Contains("No accounts connected.", tab.Markup);
        Assert.Empty(tab.FindAll(".account-card"));
        if (configured)
        {
            AssertPost(tab, Outlook.ConnectAction, "Continue to Outlook");
            AssertPost(tab, Gmail.ConnectAction, "Continue to Gmail");
            Assert.Equal(4, tab.FindAll($"form[action='{Outlook.ConnectAction}'] input[name=access][checked]").Count);
            Assert.Equal(3, tab.FindAll($"form[action='{Gmail.ConnectAction}'] input[name=access][checked]").Count);
            Assert.Contains("Mail.ReadWrite", tab.Find($"form[action='{Outlook.ConnectAction}']").TextContent);
            Assert.Contains("offline_access", tab.Find($"form[action='{Outlook.ConnectAction}']").TextContent);
            Assert.Contains("https://www.googleapis.com/auth/gmail.modify", tab.Find($"form[action='{Gmail.ConnectAction}']").TextContent);
            Assert.DoesNotContain("Change calendar", tab.Find($"form[action='{Gmail.ConnectAction}']").TextContent);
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
    public async Task ConnectedOwnerCanChangeAccessForAnEnabledAccountAndRemoveEitherAccount()
    {
        var source = new FakeAccounts([Gmail],
            [
                new("personal", "Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal", ConnectedAccountAccess.MailRead, Gmail),
                new("work", "Work mail", "Outlook", null, "/fake/remove/work", ConnectedAccountAccess.CalendarRead)
            ]);
        await using var component = CreateContext(source);

        var tab = Render(component);

        Assert.Equal(1, source.Requests);
        Assert.Collection(tab.FindAll(".account-card"),
            card =>
            {
                Assert.Equal("Personal mail", card.QuerySelector(".account-card__name")?.TextContent);
                Assert.Equal("Gmail", card.QuerySelector(".account-card__provider")?.TextContent);
                Assert.Contains("Mail: read · Calendar: none", card.TextContent);
                Assert.Contains("Change access", card.QuerySelector("summary")?.TextContent);
                Assert.NotNull(card.QuerySelector($"a[href='{Gmail.PermissionsUrl}']"));
                Assert.Equal(2, card.QuerySelectorAll("form").Length);
            },
            card =>
            {
                Assert.Equal("Work mail", card.QuerySelector(".account-card__name")?.TextContent);
                Assert.Contains("Mail: none · Calendar: read", card.TextContent);
                Assert.Single(card.QuerySelectorAll("form"));
            });
        AssertPost(tab, "/fake/reconnect/personal", "Continue to Gmail");
        Assert.Equal("1", Assert.Single(tab.FindAll("form[action='/fake/reconnect/personal'] input[name=access][checked]")).GetAttribute("value"));
        AssertPost(tab, "/fake/remove/personal", "Remove");
        AssertPost(tab, "/fake/remove/work", "Remove");
        AssertPost(tab, Gmail.ConnectAction, "Continue to Gmail");
        Assert.DoesNotContain("No accounts connected.", tab.Markup);
    }

    [Fact]
    public async Task LegacyOutcomeIsNeutralAndThereAreNoPresetForms()
    {
        var source = new FakeAccounts([Gmail],
            [new("personal", "Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal", ConnectedAccountAccess.MailRead, Gmail)]);
        await using var component = CreateContext(source);

        var tab = Render(component, "cleanup-enabled");

        Assert.Equal("Account access updated.", tab.Find("[role=status]").TextContent.Trim());
        Assert.Empty(tab.FindAll("form[action*='-mail'], form[action*='enable-cleanup']"));
        Assert.DoesNotContain("Cleanup off", tab.Markup);
    }

    [Fact]
    public async Task AddAccessOpensOnlyTheTargetAccountAndKeepsExistingAccess()
    {
        var source = new FakeAccounts([],
            [
                new("personal", "Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal", ConnectedAccountAccess.MailRead, Gmail),
                new("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work", ConnectedAccountAccess.CalendarRead, Outlook)
            ]);
        await using var component = CreateContext(source);

        var tab = Render(component, "change", changeAlias: "personal", addAccess: ConnectedAccountAccess.CalendarRead);

        var chooser = Assert.Single(tab.FindAll(".account-access[open]"));
        Assert.Equal("/fake/reconnect/personal", chooser.QuerySelector("form")?.GetAttribute("action"));
        Assert.Equal(["1", "2"], chooser.QuerySelectorAll("input[name=access][checked]").Select(input => input.GetAttribute("value")));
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
        var source = new QueuedAccounts(initial.Task, Task.FromResult<PaneAccount[]>(
            [new("work", "Work", "Outlook", null, "/remove", ConnectedAccountAccess.MailRead)]));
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

    internal static IRenderedComponent<AccountsTab> Render(BunitContext component, string? outcome = null, Guid? owner = null,
        string? changeAlias = null, ConnectedAccountAccess? addAccess = null) =>
        component.Render<AccountsTab>(parameters => parameters.Add(t => t.Title, "Accounts")
            .Add(t => t.Context, new PaneViewContext([], outcome, default, default, OwnerId: owner)
                { ChangeAccessAlias = changeAlias, AddAccess = addAccess }));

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
