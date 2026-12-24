using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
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
    public async Task AccessChooserShowsAndPreservesSelectedAdditionalAreas()
    {
        const ConnectedAccountAccess extra = (ConnectedAccountAccess)16;
        await using var context = CreateContext();
        var provider = AccountsTabTests.Outlook with
        {
            Areas = [.. AccountsTabTests.Outlook.Areas, new(extra, ["contacts.read"]) { Label = "Read contacts" }]
        };
        var chooser = context.Render<AccountAccessChooser>(parameters => parameters
            .Add(form => form.Provider, provider)
            .Add(form => form.Action, "/fake/connect")
            .Add(form => form.Label, "Connect")
            .Add(form => form.Initial, extra | ConnectedAccountAccess.MailWrite));
        Assert.Contains("Read contacts", chooser.Markup);
        await chooser.Find("input[value='4']").ChangeAsync(false);
        await chooser.Find("input[value='1']").ChangeAsync(false);
        Assert.True(chooser.Find("input[value='16']").HasAttribute("checked"));
        Assert.False(chooser.Find("button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task AccessChooserKeepsLabelsPrimaryAndScopesWhole()
    {
        await using var context = CreateContext();
        var chooser = context.Render<AccountAccessChooser>(parameters => parameters
            .Add(form => form.Provider, AccountsTabTests.Gmail)
            .Add(form => form.Action, "/fake/connect")
            .Add(form => form.Label, "Connect")
            .Add(form => form.Initial, ConnectedAccountAccess.MailRead));

        var read = chooser.Find("label:has(input[value='1'])");
        Assert.Equal("Read mail", read.QuerySelector(".account-access__label")?.TextContent);
        var scope = Assert.Single(read.QuerySelectorAll(".account-access__scopes code"));
        Assert.Equal("https://www.googleapis.com/auth/gmail.readonly", scope.TextContent);
        // Line breaks are only offered after separators, so no scope name breaks mid-word.
        Assert.Equal(["https:/", "/", "www.", "googleapis.", "com/", "auth/", "gmail.", "readonly"],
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
        await using var context = CreateContext();

        var form = context.Render<AccountActionForm>(parameters => parameters
            .Add(f => f.Action, "/fake/act").Add(f => f.Label, "Act").Add(f => f.Kind, kind));

        AccountsTabTests.AssertPost(form, "/fake/act", "Act");
        Assert.Equal(expectedClass, form.Find("button").GetAttribute("class"));
    }

    [Fact]
    public async Task CardSetsRemoveApartAsTheOnlyDangerAction()
    {
        await using var context = CreateContext();

        var card = context.Render<AccountCard>(parameters => parameters.Add(c => c.Account,
            new PaneAccount("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
                ConnectedAccountAccess.CalendarRead, AccountsTabTests.Outlook)));

        Assert.Equal("Remove", card.Find("button.account-action__danger").TextContent);
        Assert.Single(card.FindAll(".account-action__danger"));
        Assert.Equal("Continue to Outlook", Assert.Single(card.FindAll("button.button-primary")).TextContent);
        Assert.Empty(card.FindAll("[role=status]"));
    }

    [Fact]
    public async Task CardHeaderShowsTheNameProviderAndAccessAboveCollapsedSections()
    {
        await using var context = CreateContext();
        var module = context.JSInterop.SetupModule("./_content/TayOs.Panes/accounts.js");
        module.SetupVoid("observeOverflow", _ => true).SetVoidResult();

        var card = RenderCard(context, new("work", "taylor@contoso.example.com", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            ConnectedAccountAccess.MailRead | ConnectedAccountAccess.MailWrite | ConnectedAccountAccess.CalendarRead, AccountsTabTests.Outlook));

        var header = card.Find(".account-card__header");
        Assert.Equal("taylor@contoso.example.com", header.QuerySelector("h3.account-card__name")?.TextContent);
        Assert.Equal("Outlook", header.QuerySelector(".account-card__title > .account-card__provider")?.TextContent);
        Assert.Equal("Mail: read and move · Calendar: read", header.QuerySelector(".account-card__summary")?.TextContent);
        Assert.NotNull(header.QuerySelector(".account-card__actions form[action='/fake/remove/work'] button.account-action__danger"));
        Assert.Collection(card.FindAll(".account-section"),
            access =>
            {
                Assert.Equal("Change access", access.QuerySelector(".account-section__title")?.TextContent);
                Assert.Null(access.QuerySelector(".account-section__summary"));
                Assert.True(access.QuerySelector(".account-section__body")?.HasAttribute("hidden"));
                Assert.NotNull(access.QuerySelector(".account-section__body form[action='/fake/reconnect/work']"));
            },
            calendars =>
            {
                Assert.Equal("1 of 2 calendars", calendars.QuerySelector(".account-section__summary")?.TextContent);
                Assert.True(calendars.QuerySelector(".account-section__body")?.HasAttribute("hidden"));
            });
        Assert.Empty(card.FindAll("details"));
        card.WaitForAssertion(() => Assert.Single(module.Invocations, call => call.Identifier == "observeOverflow"));
    }

    [Fact]
    public async Task SectionsExpandAndRememberTheirStatePerAccountAndSection()
    {
        await using var context = CreateContext();
        const string key = "tayos.dashboard.disclosure.account-work-calendars-body";
        var read = context.JSInterop.Setup<string?>("localStorage.getItem", key);
        read.SetResult(null);
        var write = context.JSInterop.SetupVoid("localStorage.setItem", key, "true");
        write.SetVoidResult();
        var account = new PaneAccount("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            ConnectedAccountAccess.CalendarRead, AccountsTabTests.Outlook);

        var card = RenderCard(context, account);
        var toggle = card.Find("[data-section=calendars] .account-section__header");
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        Assert.Equal("account-work-calendars-body", toggle.GetAttribute("aria-controls"));
        await toggle.ClickAsync(new());

        Assert.Equal("true", card.Find("[data-section=calendars] .account-section__header").GetAttribute("aria-expanded"));
        Assert.False(card.Find("#account-work-calendars-body").HasAttribute("hidden"));
        Assert.True(card.Find("#account-work-access-body").HasAttribute("hidden"));
        Assert.Single(write.Invocations);

        read.SetResult("true");
        var reloaded = RenderCard(context, account);
        reloaded.WaitForAssertion(() => Assert.False(reloaded.Find("#account-work-calendars-body").HasAttribute("hidden")));
        Assert.True(reloaded.Find("#account-work-access-body").HasAttribute("hidden"));
    }

    [Fact]
    public async Task ASavedCollapsedSectionStillOpensWhenItNeedsAttention()
    {
        await using var context = CreateContext();
        context.JSInterop.Setup<string?>("localStorage.getItem", _ => true).SetResult("false");

        var card = RenderCard(context, new("work", "Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work",
            ConnectedAccountAccess.MailRead, AccountsTabTests.Outlook) { AddAccess = ConnectedAccountAccess.CalendarRead });

        card.WaitForAssertion(() => Assert.False(card.Find("[data-section=calendars] .account-section__header").HasAttribute("disabled")));
        Assert.False(card.Find("#account-work-access-body").HasAttribute("hidden"));
        Assert.True(card.Find("#account-work-calendars-body").HasAttribute("hidden"));
        Assert.Equal(["1", "2"], card.FindAll("#account-work-access-body input[name=access][checked]").Select(input => input.GetAttribute("value")));
    }

    [Fact]
    public async Task TurningOffReadAlsoClearsWriteAndTurningWriteOnRestoresRead()
    {
        await using var context = CreateContext();

        var chooser = context.Render<AccountAccessChooser>(parameters => parameters.Add(c => c.Provider, AccountsTabTests.Gmail)
            .Add(c => c.Initial, ConnectedAccountAccess.MailRead | ConnectedAccountAccess.MailWrite));

        chooser.Find("input[value='1']").Change(false);
        Assert.Empty(chooser.FindAll("input[name='access'][checked]"));
        Assert.True(chooser.Find("button").HasAttribute("disabled"));
        chooser.Find("input[value='4']").Change(true);
        Assert.Equal(["1", "4"], chooser.FindAll("input[name='access'][checked]").Select(input => input.GetAttribute("value")));
        Assert.False(chooser.Find("button").HasAttribute("disabled"));
    }

    [Fact]
    public async Task ConnectActionsExplainWhenNoProviderIsConfigured()
    {
        await using var context = CreateContext();

        var actions = context.Render<ConnectAccountActions>(parameters => parameters.Add(a => a.Model, []));

        Assert.Empty(actions.FindAll("form"));
        Assert.Equal("No providers are configured for new connections.", actions.Find(".connect-actions__none").TextContent);
    }

    [Fact]
    public async Task PolicyTextIsCollapsedByDefault()
    {
        await using var context = CreateContext();

        var about = context.Render<AccountsAbout>();

        Assert.False(about.Find("details").HasAttribute("open"));
        Assert.Contains("never sends or permanently deletes", about.Markup);
    }

    [Fact]
    public async Task OutcomeRendersNothingForAnUnknownCode()
    {
        await using var context = CreateContext();

        Assert.Empty(context.Render<AccountsOutcome>(parameters => parameters.Add(o => o.Model, "unknown")).Markup.Trim());
        Assert.Contains("Account connected.", context.Render<AccountsOutcome>(parameters => parameters.Add(o => o.Model, "connected")).Find("[role=status]").TextContent);
    }

    [Fact]
    public async Task TabShowsTheConnectedCountInTheCommandBarAndConnectActionsBesideIt()
    {
        await using var context = AccountsTabTests.CreateContext(new AccountsTabTests.FakeAccounts([AccountsTabTests.Gmail],
            [new("personal", "Personal mail", "Gmail", null, "/fake/remove/personal", ConnectedAccountAccess.MailRead),
             new("work", "Work mail", "Outlook", null, "/fake/remove/work", ConnectedAccountAccess.MailRead)]));

        var tab = AccountsTabTests.Render(context, "connected");

        Assert.Equal("2 connected", tab.Find(".pane-command-bar__badge").TextContent);
        Assert.NotNull(tab.Find(".pane-command-bar form[action='/fake/connect/gmail']"));
        Assert.Contains("Account connected.", tab.Find("[aria-label='Pane information'] [role=status]").TextContent);
        var main = tab.Find("[aria-label='Main content']");
        Assert.Collection(main.Children,
            list => Assert.Equal(2, list.QuerySelectorAll("li.account-card").Length),
            about => Assert.Equal("About connections, permissions and cleanup", about.QuerySelector("summary")?.TextContent));
    }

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
