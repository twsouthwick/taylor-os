using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using TayOs.Accounts;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.Today;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Accounts;

[Trait("Category", "Unit")]
public sealed class AccountsTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly PaneRoutes Routes = new([new CalendarPaneView(), new TodayPaneView()]);
    private static readonly AccountAccessDefinition MailRead = new(MailAccountAccess.ReadId, "Read mail", "Read messages.")
        { WriteId = MailAccountAccess.WriteId, GroupLabel = "Mail" };
    private static readonly AccountAccessDefinition MailWrite = new(MailAccountAccess.WriteId, "Move mail", "Read and move messages.")
        { ChoiceLabel = "Read and move", SummaryLabel = "read and move" };
    internal static readonly AccountAccessDefinition CalendarRead = new(CalendarAccountAccess.ReadId, "Read calendar", "See events.")
        { WriteId = CalendarAccountAccess.WriteId, GroupLabel = "Calendar" };
    private static readonly AccountAccessDefinition CalendarWrite = new(CalendarAccountAccess.WriteId, "Change calendar", "Change events.")
        { ChoiceLabel = "Read and change", SummaryLabel = "read and change" };
    internal static readonly AccountAccessDefinition TasksRead = new(TasksAccountAccess.ReadId, "Read tasks", "See tasks.")
        { WriteId = TasksAccountAccess.WriteId, GroupLabel = "Tasks", SelectedByDefault = false };
    internal static readonly AccountAccessDefinition TasksWrite = new(TasksAccountAccess.WriteId, "Change tasks", "Change tasks.")
        { ChoiceLabel = "Read and change", SummaryLabel = "read and change", SelectedByDefault = false };
    internal static readonly AccountProvider Outlook = new("Outlook", "/fake/connect/outlook",
        [new(MailRead, ["Mail.Read"]), new(MailWrite, ["Mail.ReadWrite"]),
         new(CalendarRead, ["Calendars.Read"]), new(CalendarWrite, ["Calendars.ReadWrite"])],
        ["openid", "profile", "email", "offline_access"])
        { SignInService = "Microsoft", AccountTypeHint = "Microsoft personal or work account" };
    internal static readonly AccountProvider Gmail = new("Gmail", "/fake/connect/gmail",
        [new(MailRead, ["https://www.googleapis.com/auth/gmail.readonly"]),
         new(MailWrite, ["https://www.googleapis.com/auth/gmail.modify"]),
         new(CalendarRead, ["https://www.googleapis.com/auth/calendar.readonly"])],
        ["openid", "profile", "email"], "https://myaccount.google.com/connections")
        { SignInService = "Google", AccountTypeHint = "Google account" };

    [Fact]
    public async Task WithoutSavedAccountsTheAccountsSectionIsNotConfigured()
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([], []));
        var section = new AccountsSection(new(new Dictionary<string, AccountProvider>()));
        var user = new RefreshingUser();

        // Act
        var configured = await section.ConfiguredWhen.ReadAsync(user, new FakeFailures(), NullLogger.Instance, default);

        // Assert
        Assert.False(configured);
    }

    [Fact]
    public async Task AnAccountWithAnUnavailableProviderStillCountsAsConfiguredAfterRefresh()
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([], []));
        var section = new AccountsSection(new(new Dictionary<string, AccountProvider>()));
        var user = new RefreshingUser();
        user.Features.Set<IUserAccountRefresh>(user);

        // Act
        var configured = await section.ConfiguredWhen.ReadAsync(user, new FakeFailures(), NullLogger.Instance, default);

        // Assert
        Assert.True(configured);
        Assert.Empty(section.SetupActions);
    }

    [Fact]
    public async Task WithoutConfiguredProvidersThereIsNoAddAccountCommand()
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([], []));

        // Act
        var tab = Render(component);

        // Assert
        Assert.Contains("No accounts connected.", tab.Markup);
        Assert.Contains("No providers are configured", tab.Markup);
        Assert.Empty(tab.FindAll("form"));
        Assert.DoesNotContain(tab.Shell().Controls, control => control.Region == PaneRegion.CommandActions);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ADisconnectedOwnerGetsAnAddAccountCommandForConfiguredProviders(int count)
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([.. new[] { Outlook, Gmail }.Take(count)], []));

        // Act
        var tab = Render(component);

        // Assert
        Assert.Contains("No accounts connected.", tab.Markup);
        Assert.Empty(tab.FindAll("form"));
        Assert.Equal(PaneRegion.CommandActions, tab.RegionOf("add-account-button"));
        Assert.Equal("./connections/accounts/add", tab.Find("a[data-action=primary]").GetAttribute("href"));
    }

    [Fact]
    public async Task WithOneProviderTheAddAccountFormSelectsItAndPostsToItsSignIn()
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([Outlook], []));

        // Act
        var tab = Render(component, setup: AccountSetupContext.Read(Routes, null, null));

        // Assert
        component.JSInterop.VerifyFocusAsyncInvoke();
        Assert.Single(tab.FindAll("#add-account input[name=connect-provider]"));
        Assert.Equal(Outlook.ConnectAction, tab.Find("input[name=connect-provider][checked]").GetAttribute("value"));
        Assert.Contains("Microsoft personal or work account", tab.Find("#add-account").TextContent);
        AssertPost(tab, Outlook.ConnectAction, "Continue to Microsoft sign-in");
        Assert.Equal(["mail.write", "calendar.write"], SelectedChoices(tab, "#add-account"));
        Assert.Equal("./connections#dashboard-heading", tab.Find("#add-account .connect-account__cancel").GetAttribute("href"));
    }

    [Fact]
    public async Task WithSeveralProvidersTheAddAccountFormWaitsForAChoice()
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([Outlook, Gmail], []));

        // Act
        var tab = Render(component, setup: AccountSetupContext.Read(Routes, null, null));

        // Assert
        component.JSInterop.VerifyFocusAsyncInvoke();
        Assert.Equal(2, tab.FindAll("#add-account input[name=connect-provider]").Count);
        Assert.Empty(tab.FindAll("#add-account input[name=connect-provider][checked]"));
        Assert.Empty(tab.FindAll("form"));
    }

    [Fact]
    public async Task ChoosingAProviderShowsOnlyItsSignInFormAndAccessChoices()
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([Outlook, Gmail], []));
        var tab = Render(component, setup: AccountSetupContext.Read(Routes, null, null));

        // Act
        await tab.Find($"input[name=connect-provider][value='{Gmail.ConnectAction}']").ChangeAsync(Gmail.ConnectAction);

        // Assert
        AssertPost(tab, Gmail.ConnectAction, "Continue to Google sign-in");
        Assert.Equal(["mail.write", "calendar.read"], SelectedChoices(tab, $"form[action='{Gmail.ConnectAction}']"));
        Assert.Empty(tab.FindAll("input[name='access.calendar.read'][value='calendar.write']"));
    }

    [Fact]
    public async Task SwitchingProvidersReplacesTheSignInFormAndAccessChoices()
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([Outlook, Gmail], []));
        var tab = Render(component, setup: AccountSetupContext.Read(Routes, null, null));
        await tab.Find($"input[name=connect-provider][value='{Gmail.ConnectAction}']").ChangeAsync(Gmail.ConnectAction);

        // Act
        await tab.Find($"input[name=connect-provider][value='{Outlook.ConnectAction}']").ChangeAsync(Outlook.ConnectAction);

        // Assert
        Assert.Equal(Outlook.ConnectAction, tab.Find("input[name=connect-provider][checked]").GetAttribute("value"));
        AssertPost(tab, Outlook.ConnectAction, "Continue to Microsoft sign-in");
        Assert.Equal(["mail.write", "calendar.write"], SelectedChoices(tab, "#add-account"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConnectPostsOnlyTheSelectedAreaChoices(bool narrowMail)
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([Outlook], []));
        var tab = Render(component, setup: AccountSetupContext.Read(Routes, null, null));
        var mail = narrowMail ? "mail.read" : "0";
        var calendar = narrowMail ? "0" : "calendar.read";
        await tab.Find($"input[name='access.mail.read'][value='{mail}']").ChangeAsync(mail);

        // Act
        await tab.Find($"input[name='access.calendar.read'][value='{calendar}']").ChangeAsync(calendar);

        // Assert
        Assert.Equal([mail, calendar], SelectedChoices(tab, "#add-account"));
        Assert.False(tab.Find("#add-account button[type=submit]").HasAttribute("disabled"));
        AssertPost(tab, Outlook.ConnectAction, "Continue to Microsoft sign-in");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TurningOffEveryAreaDisablesConnect(bool narrowMail)
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([Outlook], []));
        var tab = Render(component, setup: AccountSetupContext.Read(Routes, null, null));
        var mail = narrowMail ? "mail.read" : "0";
        var calendar = narrowMail ? "0" : "calendar.read";
        await tab.Find($"input[name='access.mail.read'][value='{mail}']").ChangeAsync(mail);
        await tab.Find($"input[name='access.calendar.read'][value='{calendar}']").ChangeAsync(calendar);

        // Act
        await tab.Find($"input[name='{(narrowMail ? "access.mail.read" : "access.calendar.read")}'][value='0']").ChangeAsync("0");

        // Assert
        Assert.True(tab.Find("#add-account button[type=submit]").HasAttribute("disabled"));
        Assert.Contains("Choose at least one kind of access", tab.Find("#add-account [role=status]").TextContent);
    }

    internal static IEnumerable<string?> SelectedChoices<T>(IRenderedComponent<T> tab, string selector)
        where T : Microsoft.AspNetCore.Components.IComponent =>
        tab.FindAll($"{selector} :is(input[name='access.mail.read'], input[name='access.calendar.read'])[checked]")
            .Select(input => input.GetAttribute("value"));

    [Fact]
    public async Task ConnectedOwnerCanChangeAccessForAnEnabledAccountAndRemoveEitherAccount()
    {
        // Arrange
        var source = ConnectedAccounts();
        await using var component = CreateContext(source);

        // Act
        var tab = Render(component);

        // Assert
        Assert.Equal(1, source.Requests);
        Assert.Collection(tab.FindAll(".account-card"),
            card =>
            {
                Assert.Equal("Personal mail", card.QuerySelector(".account-card__name")?.TextContent);
                Assert.Equal("Gmail", card.QuerySelector(".account-card__provider")?.TextContent);
                Assert.Contains("Mail: read · Calendar: none", card.TextContent);
                Assert.Equal("Change access", card.QuerySelector("[data-section=access] .account-section__title")?.TextContent);
                Assert.True(card.QuerySelector("[data-section=access] .account-section__body")?.HasAttribute("hidden"));
                Assert.NotNull(card.QuerySelector($"a[href='{Gmail.PermissionsUrl}']"));
                Assert.Single(card.QuerySelectorAll("form"));
            },
            card =>
            {
                Assert.Equal("Work mail", card.QuerySelector(".account-card__name")?.TextContent);
                Assert.Contains("Mail: none · Calendar: read", card.TextContent);
                Assert.Empty(card.QuerySelectorAll("form"));
            });
        AssertPost(tab, "/fake/reconnect/personal", "Continue to Google sign-in");
        Assert.Equal(["mail.read", "0"], SelectedChoices(tab, "form[action='/fake/reconnect/personal']"));
        Assert.Equal(2, tab.FindAll("button[aria-label^='Remove account ']").Count);
        Assert.DoesNotContain("No accounts connected.", tab.Markup);
    }

    [Theory]
    [InlineData("Personal mail", "/fake/remove/personal")]
    [InlineData("Work mail", "/fake/remove/work")]
    public async Task RemovingAConnectedAccountOffersItsConfirmedRemoval(string name, string action)
    {
        // Arrange
        await using var component = CreateContext(ConnectedAccounts());
        var tab = Render(component);

        // Act
        await tab.Find($"button[aria-label='Remove account {name}']").ClickAsync(new());

        // Assert
        AssertPost(tab, action, "Confirm removal");
    }

    private static FakeAccounts ConnectedAccounts() => new([Gmail],
        [
            new("personal", "Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal", MailAccountAccess.Read, Gmail),
            new("work", "Work mail", "Outlook", null, "/fake/remove/work", CalendarAccountAccess.Read) { PreviousAccessAreas = Outlook.Areas }
        ]);

    [Fact]
    public async Task LegacyOutcomeIsNeutralAndThereAreNoPresetForms()
    {
        // Arrange
        var source = new FakeAccounts([Gmail],
            [new("personal", "Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal", MailAccountAccess.Read, Gmail)]);
        await using var component = CreateContext(source);

        // Act
        var tab = Render(component, "cleanup-enabled");

        // Assert
        Assert.Equal("Account access updated.", tab.Find("[role=status]").TextContent.Trim());
        Assert.Empty(tab.FindAll("form[action*='-mail'], form[action*='enable-cleanup']"));
        Assert.DoesNotContain("Cleanup off", tab.Markup);
    }

    [Fact]
    public async Task AddAccessOpensOnlyTheTargetAccountAndKeepsExistingAccess()
    {
        // Arrange
        var source = new FakeAccounts([],
            [
                new("personal", "Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal", MailAccountAccess.Read, Gmail),
                new("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work", CalendarAccountAccess.Read, Outlook)
            ]);
        await using var component = CreateContext(source);

        // Act
        var tab = Render(component, "change", changeAlias: "personal", addAccess: CalendarAccountAccess.Read);

        // Assert
        var chooser = Assert.Single(tab.FindAll("[data-section=access] .account-section__body:not([hidden])"));
        Assert.Equal("/fake/reconnect/personal", chooser.QuerySelector("form")?.GetAttribute("action"));
        Assert.Equal(["mail.read", "calendar.read"], SelectedChoices(tab, "[data-section=access] .account-section__body:not([hidden])"));
    }

    [Fact]
    public async Task AddShowsRegisteredButUnavailableProviderWithoutOfferingItsForm()
    {
        // Arrange
        var unavailable = Gmail with { ProviderId = "fixture-gmail", ConnectAction = "",
            UnavailableReason = "New connections are not configured on this server." };
        await using var component = CreateContext(new FakeAccounts([Outlook], []) { UnavailableProviders = [unavailable] });
        var setup = AccountSetupContext.Read(Routes, null, null) with { FromChooser = true };

        // Act
        var tab = Render(component, setup: setup, selection: new(ConnectionDetailKind.Add));

        // Assert
        var disabled = tab.Find("input[name=connect-provider][disabled]");
        Assert.Contains("Google account", disabled.ParentElement!.TextContent);
        Assert.Equal(unavailable.UnavailableReason, tab.Find($"#{disabled.GetAttribute("aria-describedby")}").TextContent);
        AssertPost(tab, Outlook.ConnectAction, "Continue to Microsoft sign-in");
        Assert.Equal("true", tab.Find("input[name=fromChooser]").GetAttribute("value"));
    }

    [Fact]
    public async Task ContextualAddFiltersProvidersAndKeepsExistingChangeAccessSeparate()
    {
        // Arrange
        await using var component = CreateContextualContext(out _, out var setup);

        // Act
        var tab = Render(component, setup: setup);

        // Assert
        Assert.Contains("without changing events", tab.Find("#add-account").TextContent);
        Assert.Equal(Outlook.ConnectAction, Assert.Single(tab.FindAll("#add-account input[name=connect-provider]")).GetAttribute("value"));
        Assert.Equal(["0", "calendar.read"], SelectedChoices(tab, "#add-account"));
        AssertPost(tab, Outlook.ConnectAction, "Continue to Microsoft sign-in");
        Assert.Equal("./calendar#dashboard-heading", tab.Find("#add-account .connect-account__cancel").GetAttribute("href"));
        Assert.Equal("./connections/accounts/add?intent=calendar&returnTo=calendar&account=work", tab.Find(".connect-account__existing a").GetAttribute("href"));
        Assert.Single(tab.FindAll(".connect-account__existing + .connect-account__providers"));
        Assert.Empty(tab.FindAll("[data-section=access] .account-section__body:not([hidden])"));
    }

    [Fact]
    public async Task ContextualChangeAccessOpensTheSavedAccountWithTheRequestedAccess()
    {
        // Arrange
        await using var component = CreateContextualContext(out var saved, out var setup);

        // Act
        var change = Render(component, changeAlias: "work", setup: setup);

        // Assert
        var chooser = Assert.Single(change.FindAll("[data-section=access] .account-section__body:not([hidden])"));
        Assert.Equal(saved.ChangeAccessAction, chooser.QuerySelector("form")?.GetAttribute("action"));
        Assert.Equal(["mail.read", "calendar.read"], SelectedChoices(change, "[data-section=access] .account-section__body:not([hidden])"));
        Assert.Equal("calendar", chooser.QuerySelector("form input[name=intent]")?.GetAttribute("value"));
    }

    [Fact]
    public async Task ContextualAddDetailForASavedAccountShowsBothTheAddFormAndItsChangeAccess()
    {
        // Arrange
        await using var component = CreateContextualContext(out var saved, out var setup);

        // Act
        var detail = Render(component, changeAlias: "work", setup: setup, selection: new(ConnectionDetailKind.Add));

        // Assert
        Assert.Single(detail.FindAll("#add-account"));
        var detailChooser = Assert.Single(detail.FindAll("[data-section=access] .account-section__body:not([hidden])"));
        Assert.Equal(saved.ChangeAccessAction, detailChooser.QuerySelector("form")?.GetAttribute("action"));
    }

    [Fact]
    public async Task ContextualAddDetailWithoutASavedAccountShowsNoAccessSections()
    {
        // Arrange
        await using var component = CreateContextualContext(out _, out var setup);

        // Act
        var detail = Render(component, setup: setup, selection: new(ConnectionDetailKind.Add));

        // Assert
        Assert.Empty(detail.FindAll("[data-section=access]"));
    }

    private static BunitContext CreateContextualContext(out PaneAccount saved, out AccountSetupContext setup)
    {
        var mailOnly = Gmail with { Areas = Gmail.Areas.Where(area => area.Id == MailAccountAccess.ReadId).ToArray() };
        saved = new PaneAccount("work", "Synthetic work account", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            MailAccountAccess.Read, Outlook);
        setup = AccountSetupContext.Read(Routes, "calendar", "calendar");
        return CreateContext(new FakeAccounts([Outlook, mailOnly], [saved])
        {
            UnavailableProviders = [mailOnly with { ConnectAction = "", UnavailableReason = "Not configured" }],
        });
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("calendar", false)]
    public async Task GrantOnlyAccessIsOfferedInConnectionsButNotFeatureSetup(string? intent, bool isOffered)
    {
        // Arrange
        var grantOnly = Outlook with
        {
            CredentialFields = [],
            Areas = Outlook.Areas.Where(area => area.Id == CalendarAccountAccess.ReadId)
                .Select(area => area with { GrantOnly = true }).ToArray()
        };
        await using var component = CreateContext(new FakeAccounts([grantOnly], []));
        var setup = AccountSetupContext.Read(Routes, intent, null);

        // Act
        var tab = Render(component, setup: setup, selection: new(ConnectionDetailKind.Add));

        // Assert
        Assert.Equal(isOffered, tab.FindAll("#add-account input[name=connect-provider]").Count != 0);
        Assert.Equal(isOffered, tab.FindAll("input[value='calendar.read']").Count != 0);
    }

    [Fact]
    public async Task ProviderSettingsOffersOnlyItsConnectionFormAndItsOwnSavedAccounts()
    {
        // Arrange
        var gmail = Gmail with { ProviderId = "google" };
        var outlook = Outlook with { ProviderId = "graph" };
        var saved = new PaneAccount("saved", "Saved inbox", "Gmail", null, "/fake/remove/saved",
            MailAccountAccess.Read)
        {
            ProviderId = gmail.ProviderId,
        };
        var other = new PaneAccount("other", "Other inbox", "Outlook", "/fake/reconnect/other", "/fake/remove/other",
            MailAccountAccess.Read, outlook) { ProviderId = outlook.ProviderId };
        await using var context = CreateContext(new FakeAccounts([outlook, gmail], [saved, other]));

        // Act
        var tab = Render(context, setup: AccountSetupContext.Read(Routes, null, null), setupProvider: gmail.ProviderId);

        // Assert
        AssertPost(tab, gmail.ConnectAction, "Continue to Google sign-in");
        Assert.Contains("Saved inbox", tab.Markup);
        Assert.DoesNotContain("Other inbox", tab.Markup);
        Assert.Empty(tab.FindAll($"form[action='{outlook.ConnectAction}']"));
    }

    [Theory]
    [InlineData("not-registered", true, "This account setup option isn't available.")]
    [InlineData("calendar", false, "No configured providers can supply this access.")]
    [InlineData(null, false, "No account providers are configured")]
    public async Task UnavailableSetupHasNoProviderFormAndAnAccountsFallback(string? intent, bool configured, string message)
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts(configured ? [Outlook] : [], []));

        // Act
        var tab = Render(component, outcome: intent == "not-registered" ? "connected" : null,
            setup: AccountSetupContext.Read(Routes, intent, "//outside.test/"));

        // Assert
        Assert.Contains(message, tab.Find("#add-account [role=status]").TextContent);
        Assert.Empty(tab.FindAll("#add-account form"));
        Assert.Empty(tab.FindAll(".accounts-outcome"));
        Assert.Equal("./connections#dashboard-heading", tab.Find("#add-account .connect-account__cancel").GetAttribute("href"));
    }

    [Fact]
    public async Task AWriteAccessHintDoesNotSelectWriteOnAnExistingAccount()
    {
        // Arrange
        var saved = new PaneAccount("work", "Synthetic work account", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            MailAccountAccess.Read, Outlook);
        await using var component = CreateContext(new FakeAccounts([Outlook], [saved]));

        // Act
        var tab = Render(component, "change", changeAlias: "work", addAccess: MailAccountAccess.Write);

        // Assert
        Assert.Equal(["mail.read", "0"], SelectedChoices(tab, "[data-section=access] .account-section__body:not([hidden])"));
    }

    [Theory]
    [InlineData("connected", "first sync", true)]
    [InlineData("reconnected", "next sync", true)]
    [InlineData("denied", "cancelled sign-in", false)]
    [InlineData("failed", "couldn't complete", false)]
    public async Task OutcomesOfferTheNextAction(string outcome, string text, bool succeeded)
    {
        // Arrange
        var saved = new PaneAccount("work", "Synthetic work account", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            CalendarAccountAccess.Read, Outlook);
        await using var component = CreateContext(new FakeAccounts([Outlook], [saved]));

        // Act
        var tab = Render(component, outcome, setup: AccountSetupContext.Read(Routes, "calendar", ""));

        // Assert
        Assert.Contains(text, tab.Find(".accounts-outcome").TextContent);
        if (succeeded)
        {
            Assert.Equal("./calendar", tab.Find(".accounts-outcome__actions a").GetAttribute("href"));
            Assert.Contains("Back to Today", tab.Find(".accounts-outcome__actions").TextContent);
            Assert.Empty(tab.FindAll("#add-account form"));
        }
        else
        {
            AssertPost(tab, Outlook.ConnectAction, "Continue to Microsoft sign-in");
            Assert.Equal("./#dashboard-heading", tab.Find("#add-account .connect-account__cancel").GetAttribute("href"));
        }
    }

    [Theory]
    [InlineData("removed-google", "https://myaccount.google.com/connections")]
    [InlineData("removed-graph", "https://account.live.com/consent/Manage")]
    public async Task RemovalOutcomeDistinguishesLocalRemovalFromRevokingConsent(string outcome, string consentUrl)
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([], []));

        // Act
        var status = Render(component, outcome).Find("[role=status]");

        // Assert
        Assert.Contains("No provider data was changed.", status.TextContent);
        Assert.NotNull(status.QuerySelector($"a[href='{consentUrl}']"));
    }

    [Fact]
    public async Task TransientFailureDoesNotLookLikeAListWithNoConnections()
    {
        // Arrange
        await using var component = CreateContext(new FakeAccounts([], [], new TimeoutException()));

        // Act
        var tab = Render(component);

        // Assert
        Assert.Equal("Connected accounts are temporarily unavailable.", tab.Find("[data-state=unavailable][role=status]").TextContent.Trim());
        Assert.DoesNotContain("No accounts connected.", tab.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IgnoresOtherTopicsAndOtherOwnersAccountChanges(bool otherOwner)
    {
        // Arrange
        var source = new FakeAccounts([], []);
        var changes = new FakeOwnerChanges(OwnerId);
        await using var component = CreateContext(source);
        component.Services.AddSingleton<IOwnerChanges>(changes);
        component.AddCurrentUser();
        var tab = Render(component, owner: OwnerId);

        // Act
        await tab.InvokeAsync(() => changes.Publish(otherOwner ? Guid.NewGuid() : OwnerId,
            otherOwner ? ChangeTopic.Account("personal") : MailChangeTopics.Inbox("personal")));

        // Assert
        Assert.Equal(1, source.Requests);
    }

    [Fact]
    public async Task ReloadsWhenTheOwnersAccountsChange()
    {
        // Arrange
        var source = new FakeAccounts([], []);
        var changes = new FakeOwnerChanges(OwnerId);
        await using var component = CreateContext(source);
        component.Services.AddSingleton<IOwnerChanges>(changes);
        component.AddCurrentUser();
        var tab = Render(component, owner: OwnerId);
        var about = tab.FindComponent<AccountsAbout>().Instance;

        // Act
        var initialRequests = source.Requests;
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Account("personal")));

        // Assert
        Assert.Equal(1, initialRequests);
        Assert.Equal(2, source.Requests);
        Assert.Same(about, tab.FindComponent<AccountsAbout>().Instance);
    }

    [Fact]
    public async Task ShowsLoadingWhileTheFirstAccountReadIsPending()
    {
        // Arrange
        var initial = new TaskCompletionSource<PaneAccount[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var component = CreateQueuedContext(new QueuedAccounts(initial.Task), new FakeOwnerChanges(OwnerId));

        // Act
        var tab = Render(component, owner: OwnerId);

        // Assert
        Assert.Equal("Loading connected accounts…", tab.Find("[data-state=loading-accounts][role=status]").TextContent.Trim());
    }

    [Fact]
    public async Task AnOlderReadFinishingLastDoesNotReplaceANewerOne()
    {
        // Arrange
        var initial = new TaskCompletionSource<PaneAccount[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new QueuedAccounts(initial.Task, Task.FromResult<PaneAccount[]>(
            [new("work", "Work", "Outlook", null, "/remove", MailAccountAccess.Read)]));
        var changes = new FakeOwnerChanges(OwnerId);
        await using var component = CreateQueuedContext(source, changes);
        var tab = Render(component, owner: OwnerId);
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Account("work")));
        tab.WaitForState(() => tab.FindAll(".account-card").Count == 1);

        // Act
        var newerCardBeforeCompletion = tab.Find(".account-card").TextContent;
        await tab.InvokeAsync(() => initial.SetResult([]));

        // Assert
        Assert.Contains("Work", newerCardBeforeCompletion);
        Assert.Contains("Work", Assert.Single(tab.FindAll(".account-card")).TextContent);
        Assert.Empty(tab.FindAll("[data-state=loading-accounts]"));
    }

    private static BunitContext CreateQueuedContext(IAccountsPaneSource source, FakeOwnerChanges changes)
    {
        var component = new BunitContext();
        component.JSInterop.Mode = JSRuntimeMode.Loose;
        component.Services.AddSingleton(source);
        component.Services.AddSingleton<IPaneFailures, FakeFailures>();
        component.Services.AddSingleton<AntiforgeryStateProvider, FakeAntiforgeryState>();
        component.Services.AddSingleton<IOwnerChanges>(changes);
        component.AddCurrentUser();
        component.Services.AddLogging();
        component.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        return component;
    }

    [Fact]
    public async Task AReconnectJobOpensOnlyThatAccountsAccessSection()
    {
        // Arrange
        var source = new FakeAccounts([],
            [
                new("personal", "Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal", MailAccountAccess.Read, Gmail),
                new("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work", MailAccountAccess.Read, Outlook)
            ]);
        await using var component = CreateContext(source);
        WorkItemProgress Job(string alias, WorkItemStatus status, int minute) => new($"{alias}-{minute}", "Mail", "Sync", status, 100, "",
            new DateTimeOffset(2026, 1, 1, 9, minute, 0, TimeSpan.Zero), [], [], ConnectionAlias: alias);

        // Act
        var tab = component.Render<AccountsTab>(parameters => parameters.Add(t => t.Title, "Accounts")
            .Add(t => t.Context, new PaneViewContext(
                [Job("personal", WorkItemStatus.Reconnect, 2), Job("work", WorkItemStatus.Reconnect, 1), Job("work", WorkItemStatus.Completed, 3)],
                null, default, default)));

        // Assert
        var cards = tab.FindAll(".account-card");
        Assert.Contains("Reconnect required.", cards[0].QuerySelector(".account-card__warning")?.TextContent);
        Assert.Equal("Reconnect required", cards[0].QuerySelector("[data-section=access] .account-section__summary")?.TextContent);
        Assert.False(cards[0].QuerySelector("[data-section=access] .account-section__body")?.HasAttribute("hidden"));
        Assert.Null(cards[1].QuerySelector(".account-card__warning"));
        Assert.True(cards[1].QuerySelector("[data-section=access] .account-section__body")?.HasAttribute("hidden"));
    }

    [Fact]
    public async Task ShowsSavedCalendarRefreshFailureWithoutRecentJobs()
    {
        // Arrange
        await using var component = CreateSchoolCalendarContext(out _, out _);

        // Act
        var tab = Render(component, owner: OwnerId);

        // Assert
        Assert.Contains("The latest calendar refresh did not complete.", tab.Find(".account-card__warning").TextContent);
    }

    [Fact]
    public async Task ShowsSavedCalendarRefreshFailureWithoutRecentJobsAndClearsItOnSuccess()
    {
        // Arrange
        await using var component = CreateSchoolCalendarContext(out var calendars, out var changes);
        var tab = Render(component, owner: OwnerId);
        calendars.UnsuccessfulSyncs.Clear();

        // Act
        await tab.InvokeAsync(() => changes.Publish(OwnerId, ChangeTopic.Jobs));

        // Assert
        tab.WaitForAssertion(() => Assert.Empty(tab.FindAll(".account-card__warning")));
    }

    private static BunitContext CreateSchoolCalendarContext(out FakeCalendars calendars, out FakeOwnerChanges changes)
    {
        var source = new FakeAccounts([],
            [new("school", "School", "ICS calendar", null, "/fake/remove/school", CalendarAccountAccess.Read)]);
        calendars = new FakeCalendars([new CalendarAccount("school", "School", null, [], null)])
            { UnsuccessfulSyncs = ["school"] };
        changes = new FakeOwnerChanges(OwnerId);
        var component = CreateContext(source);
        component.Services.AddSingleton<ICalendarPaneSource>(calendars);
        component.Services.AddSingleton<IOwnerChanges>(changes);
        component.AddCurrentUser();
        return component;
    }

    [Fact]
    public async Task ShowsCalendarChoicesOnEachAccountWithSavedCalendars()
    {
        // Arrange
        await using var component = CreateWorkCalendarsContext(out _);

        // Act
        var tab = Render(component);

        // Assert
        var cards = tab.FindAll(".account-card");
        Assert.Empty(cards[1].QuerySelectorAll(".account-calendars"));
        var labels = cards[0].QuerySelectorAll(".account-calendars label");
        Assert.Equal(["Primary", "Holidays"], labels.Select(label => label.TextContent.Trim()));
        Assert.Equal([true, false], labels.Select(label => label.QuerySelector("input")!.HasAttribute("checked")));
        Assert.Equal(CalendarColors.Of("work", "primary").ToString(),
            labels[0].QuerySelector(".calendar-swatch")!.GetAttribute("data-color"));
    }

    [Fact]
    public async Task ChoosesCalendarsOnEachAccountWithSavedCalendars()
    {
        // Arrange
        await using var component = CreateWorkCalendarsContext(out var calendars);
        var tab = Render(component);

        // Act
        await tab.InvokeAsync(() => tab.FindAll(".account-calendars input")[0].Change(false));

        // Assert
        Assert.Equal(("work", "primary", false), Assert.Single(calendars.Changes));
        Assert.False(tab.FindAll(".account-calendars input")[0].HasAttribute("checked"));
        Assert.Empty(tab.FindAll(".account-calendars [role=status]"));
    }

    private static BunitContext CreateWorkCalendarsContext(out FakeCalendars calendars)
    {
        var source = new FakeAccounts([],
            [
                new("work", "Work mail", "Outlook", null, "/fake/remove/work", CalendarAccountAccess.Read),
                new("personal", "Personal mail", "Gmail", null, "/fake/remove/personal", MailAccountAccess.Read)
            ]);
        var work = new CalendarAccount("work", "Work mail", new(default, default,
            [new("primary", "Primary", []), new("holidays", "Holidays", [])]), ["holidays"], null);
        calendars = new FakeCalendars([work]);
        var component = CreateContext(source);
        component.Services.AddSingleton<ICalendarPaneSource>(calendars);
        return component;
    }

    [Fact]
    public async Task AFailedCalendarChangeRestoresTheSavedSelection()
    {
        // Arrange
        var source = new FakeAccounts([],
            [new("work", "Work mail", "Outlook", null, "/fake/remove/work", CalendarAccountAccess.Read)]);
        var calendars = new FakeCalendars([new CalendarAccount("work", "Work mail", new(default, default,
            [new("primary", "Primary", [])]), [], null)]) { Result = false };
        await using var component = CreateContext(source);
        component.Services.AddSingleton<ICalendarPaneSource>(calendars);
        var tab = Render(component);

        // Act
        await tab.InvokeAsync(() => tab.Find(".account-calendars input").Change(false));

        // Assert
        Assert.Equal("This calendar is no longer available.", tab.Find(".account-calendars [role=status]").TextContent);
        Assert.False(tab.Find("[data-section=calendars] .account-section__body").HasAttribute("hidden"));
        Assert.Equal("Couldn't save the last change", tab.Find("[data-section=calendars] .account-section__summary").TextContent);
        Assert.True(tab.Find(".account-calendars input").HasAttribute("checked"));
    }

    [Fact]
    public async Task AFailedCalendarLoadSaysSo()
    {
        // Arrange
        await using var component = CreateFailingCalendarsContext();

        // Act
        var tab = Render(component);

        // Assert
        Assert.Contains("Calendar settings are temporarily unavailable.", tab.Markup);
        Assert.Empty(tab.FindAll(".account-calendars"));
    }

    [Fact]
    public async Task AFailedCalendarLoadSaysSoAndCanBeRetried()
    {
        // Arrange
        await using var component = CreateFailingCalendarsContext();
        var tab = Render(component);

        // Act
        await tab.InvokeAsync(() => tab.FindAll("button").Single(button => button.TextContent == "Try again").Click());

        // Assert
        Assert.DoesNotContain("Calendar settings are temporarily unavailable.", tab.Markup);
        Assert.Single(tab.FindAll(".account-calendars input"));
    }

    private static BunitContext CreateFailingCalendarsContext()
    {
        var source = new FakeAccounts([],
            [new("work", "Work mail", "Outlook", null, "/fake/remove/work", CalendarAccountAccess.Read)]);
        var calendars = new FakeCalendars([new CalendarAccount("work", "Work mail", new(default, default,
            [new("primary", "Primary", [])]), [], null)]) { ReadFailures = 1 };
        var component = CreateContext(source);
        component.Services.AddSingleton<ICalendarPaneSource>(calendars);
        return component;
    }

    [Fact]
    public async Task AnUnsyncedAccountExplainsWhenItsCalendarsAppear()
    {
        // Arrange
        var source = new FakeAccounts([],
            [new("work", "Work mail", "Outlook", null, "/fake/remove/work", CalendarAccountAccess.Read)]);
        await using var component = CreateContext(source);
        component.Services.AddSingleton<ICalendarPaneSource>(new FakeCalendars([new CalendarAccount("work", "Work mail", null, [], null)]));

        // Act
        var tab = Render(component);

        // Assert
        Assert.Contains("Calendars appear here after the first refresh.", tab.Find(".account-calendars").TextContent);
        Assert.Empty(tab.FindAll(".account-calendars input"));
    }

    [Fact]
    public async Task DisposingThePaneCancelsItsPendingAccountRead()
    {
        // Arrange
        var source = new PendingAccounts();
        await using var component = CreateContext(source);
        Render(component);
        var cancelledBeforeDisposal = source.Token.IsCancellationRequested;

        // Act
        await component.DisposeComponentsAsync();

        // Assert
        Assert.False(cancelledBeforeDisposal);
        Assert.True(source.Token.IsCancellationRequested);
    }

    internal static BunitContext CreateContext(IAccountsPaneSource source)
    {
        var component = new BunitContext();
        component.JSInterop.Mode = JSRuntimeMode.Loose;
        component.Services.AddSingleton<IAccountsPaneSource>(source);
        component.Services.AddSingleton<IPaneFailures, FakeFailures>();
        component.Services.AddSingleton<AntiforgeryStateProvider, FakeAntiforgeryState>();
        component.Services.AddLogging();
        component.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, OwnerId.ToString()));
        component.AddCurrentUser(OwnerId);
        return component;
    }

    internal static IRenderedComponent<AccountsTab> Render(BunitContext component, string? outcome = null, Guid? owner = null,
        string? changeAlias = null, ConnectedAccountAccess? addAccess = null, AccountSetupContext? setup = null,
        string? setupProvider = null, ConnectionSelection? selection = null) =>
        component.Render<AccountsTab>(parameters => parameters.Add(t => t.Title, "Accounts")
            .Add(t => t.ConnectionDetailSelection, selection)
            .AddCascadingValue(new PaneNavigation(setup is not null ? AccountSetupLinks.Destination : AccountSetupLinks.AccountsDestination, default))
            .Add(t => t.Context, new PaneViewContext([], outcome, default, default, OwnerId: owner)
                { ChangeAccessAlias = changeAlias, AddAccess = addAccess, AccountSetup = setup, AccountSetupProvider = setupProvider }));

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
        public IReadOnlyList<AccountProvider> UnavailableProviders { get; init; } = [];
        public int Requests { get; private set; }

        public Task<PaneAccount[]> ListAsync(CancellationToken ct)
        {
            Requests++;
            return failure is not null ? Task.FromException<PaneAccount[]>(failure) : Task.FromResult(accounts);
        }
    }

    private sealed class RefreshingUser : ITayOsUser, IUserAccountRefresh
    {
        public Guid Id => OwnerId;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;

        public Task RefreshAsync(CancellationToken ct)
        {
            Features.SetKeyed("work", new AccountProviderUnavailable("work", "unavailable", "Work", MailAccountAccess.Read));
            return Task.CompletedTask;
        }
    }

    internal sealed class FakeCalendars(CalendarAccount[] accounts) : ICalendarPaneSource
    {
        public bool Result { get; init; } = true;
        public int ReadFailures { get; set; }
        public HashSet<string> UnsuccessfulSyncs { get; init; } = [];
        public List<(string, string, bool)> Changes { get; } = [];

        public Task<IReadOnlySet<string>> ReadUnsuccessfulSyncsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(UnsuccessfulSyncs.ToHashSet(StringComparer.Ordinal));

        public Task<CalendarAccount[]> ReadAsync(CancellationToken ct) => ReadFailures-- > 0
            ? Task.FromException<CalendarAccount[]>(new TimeoutException())
            : Task.FromResult(accounts.Select(account => account with { Excluded = [.. account.Excluded] }).ToArray());

        public Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct)
        {
            Changes.Add((alias, calendarId, included));
            if (Result)
            {
                var excluded = accounts.Single(account => account.Id == alias).Excluded;
                if (included) excluded.Remove(calendarId); else excluded.Add(calendarId);
            }
            return Task.FromResult(Result);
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
