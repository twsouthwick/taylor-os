using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Accounts;

[Trait("Category", "Unit")]
public sealed class AccountsComponentTests
{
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
            new PaneAccount("Work mail", "Outlook", "/fake/reconnect/work", "/fake/remove/work", "/fake/enable-cleanup/work")));

        Assert.Equal("Remove", card.Find(".account-card__remove button.account-action__danger").TextContent);
        Assert.Single(card.FindAll(".account-action__danger"));
        Assert.Equal("Enable cleanup", Assert.Single(card.FindAll("button.button-primary")).TextContent);
        Assert.Empty(card.FindAll("[role=status]"));
    }

    [Fact]
    public async Task CardMakesEnablingCalendarThePrimaryActionWhenCalendarIsOff()
    {
        await using var context = CreateContext();

        var card = context.Render<AccountCard>(parameters => parameters.Add(c => c.Account,
            new PaneAccount("Personal mail", "Gmail", "/fake/reconnect/personal", "/fake/remove/personal", "/fake/enable-cleanup/personal",
                EnableCalendarAction: "/fake/enable-calendar/personal")));

        Assert.Equal("Reconnect to enable calendar", Assert.Single(card.FindAll("button.button-primary")).TextContent);
        Assert.Null(card.Find("form[action='/fake/enable-cleanup/personal'] button").GetAttribute("class"));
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
        Assert.Contains("gmail.modify", about.Find(".cleanup-scope").TextContent);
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
        await using var context = AccountsTabTests.CreateContext(new AccountsTabTests.FakeAccounts([new("Gmail", "/fake/connect/gmail")],
            [new("Personal mail", "Gmail", null, "/fake/remove/personal"), new("Work mail", "Outlook", null, "/fake/remove/work")]));

        var tab = AccountsTabTests.Render(context, "connected");

        Assert.Equal("2 connected", tab.Find(".pane-command-bar__badge").TextContent);
        Assert.NotNull(tab.Find(".pane-command-bar form[action='/fake/connect/gmail']"));
        Assert.Contains("Account connected.", tab.Find("[aria-label='Pane information'] [role=status]").TextContent);
        var main = tab.Find("[aria-label='Main content']");
        Assert.Collection(main.Children,
            list => Assert.Equal(2, list.QuerySelectorAll("li.account-card").Length),
            about => Assert.Equal("About connections, permissions and cleanup", about.QuerySelector("summary")?.TextContent));
    }

    private static BunitContext CreateContext()
    {
        var context = new BunitContext();
        context.Services.AddSingleton<AntiforgeryStateProvider, AccountsTabTests.FakeAntiforgeryState>();
        return context;
    }
}
