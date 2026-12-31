using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Accounts;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Accounts;

[Trait("Category", "Unit")]
public sealed class AccountsComponentTests
{
    [Fact]
    public async Task AccessChooserShowsStandaloneCopyAndWarningAndPreservesItsSelection()
    {
        // Arrange
        var extra = new AccountAccessDefinition("notifications.read", "Notifications", "See notifications in your inbox.");
        await using var context = CreateContext();
        var provider = AccountsTabTests.Outlook with
        {
            Areas = [.. AccountsTabTests.Outlook.Areas, new(extra, ["notifications"], IncludesWriteAccess: true)]
        };
        var chooser = context.Render<AccountAccessChooser>(parameters => parameters
            .Add(form => form.Provider, provider)
            .Add(form => form.Action, "/fake/connect")
            .Add(form => form.Initial, new ConnectedAccountAccess(extra.Id) | MailAccountAccess.Write));

        // Act
        await chooser.Find("input[name='access.mail.read'][value='0']").ChangeAsync("0");

        // Assert
        var notifications = chooser.Find("label:has(input[value='notifications.read'])");
        Assert.Contains("Notifications", notifications.TextContent);
        Assert.Contains("See notifications in your inbox.", notifications.TextContent);
        Assert.Contains("Includes write access", notifications.TextContent);
        Assert.True(notifications.QuerySelector("input[type=checkbox][checked]") is not null);
        Assert.False(chooser.Find("button").HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(true, "0")]
    [InlineData(false, "tasks.write")]
    public async Task TasksAccessIsOptInForNewConnectionsAndReflectsExistingConsent(bool addingAccount, string initialChoice)
    {
        // Arrange
        await using var context = CreateContext();

        // Act
        var chooser = RenderTasksChooser(context, addingAccount);

        // Assert
        Assert.Equal(initialChoice, chooser.Find("input[name='access.tasks.read'][checked]").GetAttribute("value"));
        Assert.Equal(["Read and change", "Read only", "Off"],
            chooser.FindAll("[aria-label=Tasks] label span").Select(label => label.TextContent));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChoosingReadOnlyTasksAccessKeepsTheOtherAreaChoices(bool addingAccount)
    {
        // Arrange
        await using var context = CreateContext();
        var chooser = RenderTasksChooser(context, addingAccount);

        // Act
        await chooser.Find("input[name='access.tasks.read'][value='tasks.read']").ChangeAsync("tasks.read");

        // Assert
        Assert.True(chooser.Find("input[name='access.tasks.read'][value='tasks.read']").HasAttribute("checked"));
        Assert.True(chooser.Find("input[name='access.mail.read'][value='mail.read']").HasAttribute("checked"));
    }

    [Theory]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, false, true)]
    public async Task ExplicitCredentialAccessStartsEmptyOnlyOnNewConnections(bool requireExplicitSelection, bool addingAccount,
        bool hasSetupIntent, bool hasInitialSelection)
    {
        // Arrange
        await using var context = CreateContext();
        var provider = AccountsTabTests.Outlook with { CredentialFields = [], RequireExplicitAccessSelection = requireExplicitSelection };
        var initial = MailAccountAccess.Read;
        var setup = hasSetupIntent ? new AccountSetupContext("mail", new(initial, "Read mail.", "Open Mail"), null, null) : null;

        // Act
        var chooser = context.Render<AccountAccessChooser>(parameters => parameters
            .Add(form => form.Provider, provider)
            .Add(form => form.Action, "/fake/connect")
            .Add(form => form.Initial, initial)
            .Add(form => form.AddingAccount, addingAccount)
            .Add(form => form.Setup, setup));

        // Assert
        Assert.Equal(hasInitialSelection, chooser.Find("input[value='mail.read']").HasAttribute("checked"));
        Assert.Equal(!hasInitialSelection, chooser.Find("button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AccessChooserNamesTasksScopesInTheTechnicalDetails()
    {
        // Arrange
        await using var context = CreateContext();
        var provider = AccountsTabTests.Gmail with
        {
            Areas = [.. AccountsTabTests.Gmail.Areas, new(AccountsTabTests.TasksRead, ["tasks.readonly"]),
                new(AccountsTabTests.TasksWrite, ["tasks"])]
        };

        // Act
        var chooser = context.Render<AccountAccessChooser>(parameters => parameters
            .Add(form => form.Provider, provider)
            .Add(form => form.Action, "/fake/connect")
            .Add(form => form.Initial, MailAccountAccess.Read));

        // Assert
        var labels = chooser.FindAll("details th").Select(header => header.TextContent).ToArray();
        Assert.Contains("Read tasks", labels);
        Assert.Contains("Change tasks", labels);
    }

    [Fact]
    public async Task AccessChooserKeepsLabelsPrimaryAndScopesWhole()
    {
        // Arrange
        await using var context = CreateContext();

        // Act
        var chooser = context.Render<AccountAccessChooser>(parameters => parameters
            .Add(form => form.Provider, AccountsTabTests.Gmail)
            .Add(form => form.Action, "/fake/connect")
            .Add(form => form.Initial, MailAccountAccess.Read));

        // Assert
        var read = chooser.Find("label:has(input[name='access.mail.read'][value='mail.read'])");
        Assert.Equal("Read only", read.QuerySelector("span")?.TextContent);
        var details = chooser.Find("details");
        Assert.False(details.HasAttribute("open"));
        Assert.Empty(chooser.FindAll("code:not(details code)"));
        var row = chooser.Find("details tr");
        Assert.Equal("Read mail", row.QuerySelector("th")?.TextContent);
        var scope = Assert.Single(row.QuerySelectorAll(".account-access__scopes code"));
        Assert.Equal("https://www.googleapis.com/auth/gmail.readonly", scope.TextContent);
        // Line breaks are only offered after separators, so no scope name breaks mid-word.
        Assert.Equal(["https:/", "/", "www.googleapis.com/", "auth/", "gmail.readonly"],
            scope.ChildNodes.Where(node => node.NodeType == AngleSharp.Dom.NodeType.Text).Select(node => node.TextContent));
        Assert.Equal(["openid", "profile", "email"],
            chooser.FindAll(".account-access__sign-in code").Select(code => code.TextContent));
    }

    [Theory]
    [InlineData(AccountActionKind.Primary, "button-primary")]
    [InlineData(AccountActionKind.Danger, "account-action__danger")]
    [InlineData(AccountActionKind.Secondary, null)]
    public async Task ActionFormStylesItsButtonByKind(AccountActionKind kind, string? expectedClass)
    {
        // Arrange
        await using var context = CreateContext();

        // Act
        var form = context.Render<AccountActionForm>(parameters => parameters
            .Add(f => f.Action, "/fake/act").Add(f => f.Label, "Act").Add(f => f.Kind, kind));

        // Assert
        AccountsTabTests.AssertPost(form, "/fake/act", "Act");
        Assert.Equal(expectedClass, form.Find("button").GetAttribute("class"));
    }

    [Fact]
    public async Task CardSetsRemoveApartAsTheOnlyDangerAction()
    {
        // Arrange
        await using var context = CreateContext();

        // Act
        var card = RenderRemovableCard(context);

        // Assert
        var remove = card.Find("button[aria-label='Remove account Work mail']");
        Assert.Equal("destructive", remove.GetAttribute("data-action"));
        Assert.Empty(card.FindAll("form[action='/fake/remove/work']"));
        Assert.Equal("Continue to Microsoft sign-in", Assert.Single(card.FindAll("button.button-primary")).TextContent);
        Assert.Empty(card.FindAll("[role=status]"));
    }

    [Fact]
    public async Task RemovingAnAccountAsksForConfirmationBeforePosting()
    {
        // Arrange
        await using var context = CreateContext();
        var card = RenderRemovableCard(context);

        // Act
        await card.Find("button[aria-label='Remove account Work mail']").ClickAsync(new());

        // Assert
        Assert.Contains("Disconnect Work mail", card.Find("[role=status]").TextContent);
        AccountsTabTests.AssertPost(card, "/fake/remove/work", "Confirm removal");
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("/fake/check/work", false, true)]
    [InlineData("/fake/check/work", true, false)]
    public async Task OnlyAHealthyOptedInConnectionCanBeChecked(string? action, bool needsUpdate, bool canCheck)
    {
        // Arrange
        await using var context = CreateContext();
        var account = new PaneAccount("work", "Calendar", "Server", "/fake/reconnect/work", "/fake/remove/work",
            CalendarAccountAccess.Read, AccountsTabTests.Outlook with { CredentialFields = [] })
        {
            CheckConnectionAction = action,
            NeedsReconnect = needsUpdate
        };

        // Act
        var card = RenderCard(context, account);

        // Assert
        if (canCheck)
            AccountsTabTests.AssertPost(card, action!, "Check connection");
        else
            Assert.DoesNotContain("Check connection", card.Markup);
    }

    [Theory]
    [InlineData(3, false, "Key expires in 3 days.")]
    [InlineData(0, true, "Update your key to use this account again.")]
    public async Task TheAccountCardExplainsKeyExpiryAndOffersAnUpdate(int days, bool expired, string warning)
    {
        // Arrange
        await using var context = CreateContext();
        var provider = AccountsTabTests.Outlook with { CredentialFields = [] };
        var clock = new FakeTimeProvider();
        var account = new PaneAccount("work", "Calendar", "Server", "/fake/reconnect/work", "/fake/remove/work",
            CalendarAccountAccess.Read, provider)
        {
            KeyCredential = new(clock.GetUtcNow().AddDays(days), clock),
            CalendarSyncWarning = "The latest calendar refresh did not complete."
        };

        // Act
        var card = RenderCard(context, account);

        // Assert
        var warnings = card.FindAll(".account-card__warning").Select(message => message.TextContent.Trim()).ToArray();
        Assert.Contains(warning, warnings);
        Assert.Equal(!expired, warnings.Contains(account.CalendarSyncWarning));
        Assert.Equal("Update key", card.Find("[data-section=access] .account-section__title").TextContent);
    }

    [Theory]
    [InlineData(2, "Key expires in 1 day.")]
    [InlineData(1, "Update your key to use this account again.")]
    public async Task AnOpenCardRefreshesWhenTheKeyCountdownChanges(int days, string warning)
    {
        // Arrange
        await using var context = CreateContext();
        var clock = new FakeTimeProvider();
        var provider = AccountsTabTests.Outlook with { CredentialFields = [] };
        var account = new PaneAccount("work", "Calendar", "Server", "/fake/reconnect/work", "/fake/remove/work",
            CalendarAccountAccess.Read, provider) { KeyCredential = new(clock.GetUtcNow().AddDays(days), clock) };
        var card = RenderCard(context, account);

        // Act
        clock.Advance(TimeSpan.FromDays(1));

        // Assert
        card.WaitForAssertion(() => Assert.Equal(warning, card.Find(".account-card__warning").TextContent.Trim()));
    }

    [Fact]
    public async Task CardHeaderShowsTheNameProviderAndAccessAboveCollapsedSections()
    {
        // Arrange
        await using var context = CreateContext();

        // Act
        var card = RenderCard(context, new("work", "taylor@contoso.example.com", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            MailAccountAccess.Read | MailAccountAccess.Write | CalendarAccountAccess.Read, AccountsTabTests.Outlook));

        // Assert
        var header = card.Find(".account-card__header");
        Assert.Equal("taylor@contoso.example.com", header.QuerySelector("h3.account-card__name")?.TextContent);
        Assert.Equal("Outlook", header.QuerySelector(".account-card__title > .account-card__provider")?.TextContent);
        Assert.Equal("Mail: read and move · Calendar: read", header.QuerySelector(".account-card__summary")?.TextContent);
        Assert.Null(header.QuerySelector("[data-action=destructive]"));
        Assert.NotNull(card.Find(".account-card__sections + .action-confirmation [data-action=destructive]"));
        Assert.Collection(card.FindAll(".account-section"),
            access =>
            {
                Assert.Equal("Change access", access.QuerySelector(".account-section__title")?.TextContent);
                Assert.Null(access.QuerySelector(".account-section__summary"));
                Assert.True(access.QuerySelector(".account-section__body")?.HasAttribute("hidden"));
                Assert.NotNull(access.QuerySelector(".account-section__body form[action='/fake/reconnect/work']"));
                Assert.NotNull(access.QuerySelector("details:not([open]) > summary"));
            },
            calendars =>
            {
                Assert.Equal("1 of 2 calendars", calendars.QuerySelector(".account-section__summary")?.TextContent);
                Assert.True(calendars.QuerySelector(".account-section__body")?.HasAttribute("hidden"));
            });
    }

    [Fact]
    public async Task CardKeepsLongAccountIdentityFullyReadableWithoutATooltip()
    {
        // Arrange
        await using var context = CreateContext();
        const string name = "taylor.southwick+long-identifier@contoso-example-organization.onmicrosoft.example";

        // Act
        var card = RenderCard(context, new("work", name, "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            MailAccountAccess.Read | CalendarAccountAccess.Read, AccountsTabTests.Outlook));

        // Assert
        var header = card.Find(".account-card__header");
        Assert.Equal(name, header.QuerySelector(".account-card__name")?.TextContent);
        Assert.Null(header.QuerySelector(".account-card__name")?.GetAttribute("title"));
        Assert.Equal("Outlook", header.QuerySelector(".account-card__provider")?.TextContent);
        Assert.Equal("Mail: read · Calendar: read", header.QuerySelector(".account-card__summary")?.TextContent);
    }

    [Fact]
    public async Task SectionsStartCollapsedAndControlTheirBodies()
    {
        // Arrange
        await using var context = CreateContext();
        context.JSInterop.Setup<string?>("localStorage.getItem", "tayos.dashboard.disclosure.account-work-calendars-body").SetResult(null);

        // Act
        var card = RenderCard(context, WorkAccount());

        // Assert
        var toggle = card.Find("[data-section=calendars] .account-section__header");
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        Assert.Equal("account-work-calendars-body", toggle.GetAttribute("aria-controls"));
    }

    [Fact]
    public async Task SectionsExpandAndRememberTheirStatePerAccountAndSection()
    {
        // Arrange
        await using var context = CreateContext();
        const string key = "tayos.dashboard.disclosure.account-work-calendars-body";
        context.JSInterop.Setup<string?>("localStorage.getItem", key).SetResult(null);
        var write = context.JSInterop.SetupVoid("localStorage.setItem", key, "true");
        write.SetVoidResult();
        var card = RenderCard(context, WorkAccount());

        // Act
        await card.Find("[data-section=calendars] .account-section__header").ClickAsync(new());

        // Assert
        Assert.Equal("true", card.Find("[data-section=calendars] .account-section__header").GetAttribute("aria-expanded"));
        Assert.False(card.Find("#account-work-calendars-body").HasAttribute("hidden"));
        Assert.True(card.Find("#account-work-access-body").HasAttribute("hidden"));
        Assert.Single(write.Invocations);
    }

    [Fact]
    public async Task ARememberedOpenSectionOpensWhenTheCardRendersAgain()
    {
        // Arrange
        await using var context = CreateContext();
        context.JSInterop.Setup<string?>("localStorage.getItem", "tayos.dashboard.disclosure.account-work-calendars-body").SetResult("true");

        // Act
        var reloaded = RenderCard(context, WorkAccount());

        // Assert
        reloaded.WaitForAssertion(() => Assert.False(reloaded.Find("#account-work-calendars-body").HasAttribute("hidden")));
        Assert.True(reloaded.Find("#account-work-access-body").HasAttribute("hidden"));
    }

    [Fact]
    public async Task ExistingAccountPreselectsRequestedStandaloneReadAccessWithoutPreselectingWrites()
    {
        // Arrange
        await using var context = CreateContext();
        var read = new AccountAccessDefinition("example.read", "Read examples", "See examples.");
        var readWrite = new AccountAccessDefinition("example.manage", "Manage examples", "See and change examples.");
        var provider = AccountsTabTests.Outlook with
        {
            Areas = [.. AccountsTabTests.Outlook.Areas, new(read, ["example.read"]),
                new(readWrite, ["example.manage"], IncludesWriteAccess: true)]
        };
        var account = new PaneAccount("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            MailAccountAccess.Read, provider)
        {
            AddAccess = new ConnectedAccountAccess(read.Id, readWrite.Id, CalendarAccountAccess.WriteId)
        };

        // Act
        var card = RenderCard(context, account);

        // Assert
        Assert.True(card.Find("input[value='example.read']").HasAttribute("checked"));
        Assert.False(card.Find("input[value='example.manage']").HasAttribute("checked"));
        Assert.False(card.Find("input[value='calendar.write']").HasAttribute("checked"));
        Assert.True(card.Find("input[value='mail.read']").HasAttribute("checked"));
    }

    [Fact]
    public async Task ASavedCollapsedSectionStillOpensWhenItNeedsAttention()
    {
        // Arrange
        await using var context = CreateContext();
        context.JSInterop.Setup<string?>("localStorage.getItem", _ => true).SetResult("false");

        // Act
        var card = RenderCard(context, new("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            MailAccountAccess.Read, AccountsTabTests.Outlook) { AddAccess = CalendarAccountAccess.Read });

        // Assert
        card.WaitForAssertion(() => Assert.False(card.Find("[data-section=calendars] .account-section__header").HasAttribute("disabled")));
        Assert.False(card.Find("#account-work-access-body").HasAttribute("hidden"));
        Assert.True(card.Find("#account-work-calendars-body").HasAttribute("hidden"));
        Assert.Equal(["mail.read", "calendar.read"], AccountsTabTests.SelectedChoices(card, "#account-work-access-body"));
    }

    [Fact]
    public async Task PolicyTextIsCollapsedByDefault()
    {
        // Arrange
        await using var context = CreateContext();

        // Act
        var about = context.Render<AccountsAbout>();

        // Assert
        Assert.False(about.Find("details").HasAttribute("open"));
        Assert.Contains("never sends or permanently deletes", about.Markup);
    }

    [Fact]
    public async Task OutcomeRendersNothingForAnUnknownCode()
    {
        // Arrange
        await using var context = CreateContext();

        // Act
        var outcome = context.Render<AccountsOutcome>(parameters => parameters.Add(o => o.Model, new("unknown")));

        // Assert
        Assert.Empty(outcome.Markup.Trim());
    }

    [Fact]
    public async Task OutcomeAnnouncesAKnownCode()
    {
        // Arrange
        await using var context = CreateContext();

        // Act
        var outcome = context.Render<AccountsOutcome>(parameters => parameters.Add(o => o.Model, new("connected")));

        // Assert
        Assert.Contains("Account connected.", outcome.Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task TheAccountsPaneShowsTheConnectedCountAndKeepsConnectFormsInTheMainContent()
    {
        // Arrange
        await using var context = AccountsTabTests.CreateContext(new AccountsTabTests.FakeAccounts([AccountsTabTests.Gmail],
            [new("personal", "Personal mail", "Gmail", null, "/fake/remove/personal", MailAccountAccess.Read),
             new("work", "Work mail", "Outlook", null, "/fake/remove/work", MailAccountAccess.Read)]));

        // Act
        var tab = AccountsTabTests.Render(context, setup: new(null, null, null, null));

        // Assert
        Assert.Equal("2 connected", tab.Shell().Badge);
        Assert.DoesNotContain(tab.Shell().Controls, control => control.Region is PaneRegion.CommandInfo or PaneRegion.CommandActions && control is not PaneButtonControl);
        Assert.Equal(["connect-providers", "connected-accounts", "about-connections"], tab.RegionControlIds(PaneRegion.Main));
        Assert.NotNull(tab.Find("form[action='/fake/connect/gmail']"));
        Assert.Equal(2, tab.FindAll("li.account-card").Count);
        Assert.Equal("About connections, permissions and cleanup", tab.Find(".accounts-about summary").TextContent);
    }

    [Fact]
    public async Task AnUnreadableOAuthAccountOffersReconnectWithItsPreviousAccessAndKeepsRemoval()
    {
        // Arrange
        await using var context = CreateContext();
        var account = new PaneAccount("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            MailAccountAccess.Read | MailAccountAccess.Write, AccountsTabTests.Outlook)
            { SavedSignInUnreadable = true };

        // Act
        var card = RenderCard(context, account);

        // Assert
        Assert.Contains("Needs reconnect", card.Find("[role=status]").TextContent);
        Assert.Contains("can't read this account's saved sign-in", card.Find("[role=status]").TextContent);
        AccountsTabTests.AssertPost(card, "/fake/reconnect/work", "Reconnect");
        Assert.Equal(["mail.read", "mail.write"], card.FindAll("input[name='access']").Select(input => input.GetAttribute("value")));
        Assert.NotNull(card.Find("button[aria-label='Remove account Work mail']"));
        Assert.Empty(card.FindAll(".account-section"));
    }

    [Fact]
    public async Task AnUnreadableServerAccountAsksForFullCredentialsInTheExistingReconnectForm()
    {
        // Arrange
        await using var context = CreateContext();
        var provider = new AccountProvider("Server", "/fake/connect", [new(AccountsTabTests.CalendarRead, [])], [])
        {
            CredentialFields = [new("address", "Address", AccountCredentialFieldKind.Address), new("secret", "Password", AccountCredentialFieldKind.Secret)]
        };
        var account = new PaneAccount("work", "Work calendar", "Server", "/fake/credentials/reconnect/work", "/fake/remove/work",
            CalendarAccountAccess.Read, provider) { SavedSignInUnreadable = true };

        // Act
        var card = RenderCard(context, account);

        // Assert
        Assert.Equal("Reconnect", card.Find(".account-section__title").TextContent);
        AccountsTabTests.AssertPost(card, "/fake/credentials/reconnect/work", "Verify and update");
        Assert.All(card.FindAll("input[name^='credential.']"), input =>
        {
            Assert.True(input.HasAttribute("required"));
            Assert.Null(input.GetAttribute("value"));
        });
        Assert.Equal(2, card.FindAll("input[name^='credential.']").Count);
    }

    private static IRenderedComponent<AccountAccessChooser> RenderTasksChooser(BunitContext context, bool addingAccount)
    {
        var provider = AccountsTabTests.Outlook with
        {
            Areas = [.. AccountsTabTests.Outlook.Areas, new(AccountsTabTests.TasksRead, ["Tasks.Read"]),
                new(AccountsTabTests.TasksWrite, ["Tasks.ReadWrite"])]
        };
        return context.Render<AccountAccessChooser>(parameters => parameters
            .Add(form => form.Provider, provider)
            .Add(form => form.Action, "/fake/access")
            .Add(form => form.Initial, MailAccountAccess.Read | TasksAccountAccess.Write)
            .Add(form => form.AddingAccount, addingAccount));
    }

    private static IRenderedComponent<AccountCard> RenderRemovableCard(BunitContext context) =>
        context.Render<AccountCard>(parameters => parameters.Add(c => c.Account,
            new PaneAccount("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
                CalendarAccountAccess.Read, AccountsTabTests.Outlook)));

    private static PaneAccount WorkAccount() => new("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
        CalendarAccountAccess.Read, AccountsTabTests.Outlook);

    private static IRenderedComponent<AccountCard> RenderCard(BunitContext context, PaneAccount account) =>
        context.Render<AccountCard>(parameters => parameters.Add(c => c.Account, account)
            .Add(c => c.Calendars, new CalendarAccount("work", "Work mail", new(default, default,
                [new("primary", "Primary", []), new("holidays", "Holidays", [])]), ["holidays"], null)));

    private static BunitContext CreateContext()
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddSingleton<AntiforgeryStateProvider, AccountsTabTests.FakeAntiforgeryState>();
        return context;
    }
}
