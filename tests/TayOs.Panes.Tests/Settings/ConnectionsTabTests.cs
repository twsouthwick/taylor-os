using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Settings;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Settings;

[Trait("Category", "Unit")]
public sealed class ConnectionsTabTests
{
    private static readonly Guid OwnerId = Guid.NewGuid();
    private static readonly ConnectionAttention Expired = new("Reconnect needed", "Sign in again to restore access.");
    private static readonly ConnectionAttention Paused = new("Forecast paused", "Resume forecasts for this place.");

    [Fact]
    public async Task ListsNeedsAttentionFirstThenEachGroupInRegistrationOrder()
    {
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account",
            [new("work", "Work mail", "Outlook"), new("home", "Home", "Gmail", Expired)]) { HasSettings = true };
        var places = new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth", Paused)]);
        await using var ui = CreateContext(accounts, places);

        var tab = Render(ui, ConnectionRoutes.List);

        Assert.Equal(["Home", "Cabin"], tab.FindAll(".connections-attention li .connection-row__title").Select(title => title.TextContent));
        Assert.Equal(["./settings/connections/accounts/home", "./settings/connections/places/7"],
            tab.FindAll(".connections-attention a").Select(link => link.GetAttribute("href")));
        Assert.Contains("Sign in again to restore access.", tab.Find(".connections-attention").TextContent);
        Assert.Equal(["accounts", "places"], tab.FindAll(".connections-group").Select(group => group.GetAttribute("data-group")));
        Assert.Equal(["2 saved", "1 saved"], tab.FindAll(".connections-group__count").Select(count => count.TextContent));
        Assert.Equal(["Work mail", "Home"],
            tab.FindAll("[data-group=accounts] .connections-group__rows .connection-row__title").Select(title => title.TextContent));
        Assert.Equal(["./settings/connections/accounts/add", "./settings/connections/places/add"],
            tab.FindAll(".connections-group__add").Select(link => link.GetAttribute("href")));
        Assert.Equal("./settings/connections/accounts", tab.Find("[data-group=accounts] h3 a").GetAttribute("href"));
        Assert.Empty(tab.FindAll("[data-group=places] h3 a"));
        Assert.Empty(tab.FindAll("[aria-current], .connection-detail-head"));
    }

    [Fact]
    public async Task HidesNeedsAttentionWhenNothingNeedsIt()
    {
        await using var ui = CreateContext(new FakeGroup("accounts", "Accounts", "Connect an account", [new("work", "Work", "Outlook")]));

        var tab = Render(ui, ConnectionRoutes.List);

        Assert.Empty(tab.FindAll(".connections-attention"));
        Assert.Single(tab.FindAll(".connections-group__rows li"));
    }

    [Fact]
    public async Task AddConnectionOffersOwnerChoicesInRegistrationOrder()
    {
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account", []) { AddDescription = "Bring in mail." };
        var places = new FakeGroup("places", "Places", "Save a place", []) { AddDescription = "See local forecasts." };
        var services = new FakeGroup("services", "Services", null, []) { HasSettings = true };
        await using var ui = CreateContext(accounts, services, places);
        var routes = ui.Services.GetRequiredService<PaneRoutes>();
        var list = Render(ui, ConnectionRoutes.List);
        var start = list.Find("a[href='./settings/connections/add']");
        Assert.Contains("Add connection", start.TextContent);
        Assert.Empty(list.FindAll("a[href='./settings/connections/services/add']"));
        var tab = Render(ui, routes.Match(start.GetAttribute("href")![2..])!);

        var chooser = tab.Find("[aria-labelledby=connection-chooser-title]");
        Assert.Equal(["Connect an account", "Save a place"], chooser.QuerySelectorAll("strong").Select(node => node.TextContent));
        Assert.Equal(["Bring in mail.", "See local forecasts."], chooser.QuerySelectorAll("small").Select(node => node.TextContent));
        Assert.Equal(ConnectionRoutes.Add("places"), routes.Match(chooser.QuerySelectorAll("a")[1].GetAttribute("href")![2..]));
        Assert.Contains("fromChooser=true", chooser.QuerySelectorAll("a")[1].GetAttribute("href"));
    }

    [Fact]
    public async Task CompletionShowsConfirmationWithTheSelectedItem()
    {
        await using var ui = CreateContext(new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth")]));
        var tab = Render(ui, ConnectionRoutes.Item("places", "7"), confirmation: "Saved Cabin.");
        var detail = tab.Find(".pane-layout__detail");

        Assert.Contains("Saved Cabin.", detail.QuerySelector("[role=status]")?.TextContent);
        Assert.Equal("Row 7", detail.QuerySelector("[data-owner]")?.TextContent);
        Assert.Equal("./settings/connections/places/7", tab.Find("a[aria-current=true]").GetAttribute("href"));
    }

    [Fact]
    public async Task WithNothingConnectedExplainsEachKindIsOptionalAndOffersEveryAddAction()
    {
        await using var ui = CreateContext(new FakeGroup("accounts", "Accounts", "Connect an account", []) { HasSettings = true },
            new FakeGroup("places", "Places", "Save a place", []));

        var tab = Render(ui, ConnectionRoutes.List);

        var empty = tab.Find(".connections-empty");
        Assert.Equal("Nothing connected yet", empty.QuerySelector("h3")!.TextContent);
        Assert.Contains("Each kind of connection is optional.", empty.TextContent);
        Assert.Equal(["./settings/connections/accounts", "./settings/connections/accounts/add", "./settings/connections/places/add"],
            empty.QuerySelectorAll("a").Select(link => link.GetAttribute("href")));
        Assert.Equal("Account settings", tab.Find(".connections-empty__settings").TextContent);
        Assert.Empty(tab.FindAll(".connections-group"));
    }

    [Fact]
    public async Task AFailedReloadOfAnEmptyGroupStillOffersRetry()
    {
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account", []);
        await using var ui = CreateContext(accounts, new FakeGroup("places", "Places", "Save a place", []));
        var tab = Render(ui, ConnectionRoutes.List);
        Assert.Single(tab.FindAll(".connections-empty"));

        accounts.Fail = true;
        await tab.InvokeAsync(() => Changes(ui).Publish(OwnerId, FakeGroup.Topic));

        tab.WaitForAssertion(() => Assert.Contains("Accounts are temporarily unavailable.", tab.Find("[data-group=accounts]").TextContent));
        Assert.Empty(tab.FindAll(".connections-empty"));
        Assert.Single(tab.FindAll("[data-group=accounts] button"));
    }

    [Fact]
    public async Task ARefreshThatRemovesTheSelectedRowReturnsToTheList()
    {
        PaneDestination? navigated = null;
        var places = new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth"), new("8", "Home", "Seattle")]);
        await using var ui = CreateContext(places);
        var tab = Render(ui, ConnectionRoutes.Item("places", "7"), destination => navigated = destination);

        places.Rows = [new("7", "Cabin", "Leavenworth")];
        await tab.InvokeAsync(() => Changes(ui).Publish(OwnerId, FakeGroup.Topic));
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll(".connections-group__rows li")));
        Assert.Null(navigated);

        places.Rows = [new("8", "Home", "Seattle")];
        await tab.InvokeAsync(() => Changes(ui).Publish(OwnerId, FakeGroup.Topic));
        tab.WaitForAssertion(() => Assert.Equal(ConnectionRoutes.List, navigated));
    }

    private static FakeOwnerChanges Changes(BunitContext ui) => (FakeOwnerChanges)ui.Services.GetRequiredService<IOwnerChanges>();

    [Fact]
    public async Task SelectedRowShowsItsOwnerDetailWithAHeaderAndTheOwnersPresentation()
    {
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account", [new("home", "Home", "Gmail", Expired)]);
        await using var ui = CreateContext(accounts);

        var tab = Render(ui, ConnectionRoutes.Item("accounts", "home"));

        var detail = tab.Find(".pane-layout__detail");
        Assert.Equal("Home", detail.GetAttribute("aria-label"));
        Assert.Equal("tall", detail.GetAttribute("data-sheet"));
        Assert.Equal("Accounts", tab.Find(".connection-detail-head__group").TextContent);
        Assert.Contains("Sign in again to restore access.", tab.Find(".connection-detail-head").TextContent);
        Assert.Equal("Row home", detail.QuerySelector("[data-owner]")!.TextContent);
        Assert.All(tab.FindAll("a[aria-current=true]"), link => Assert.Equal("./settings/connections/accounts/home", link.GetAttribute("href")));
        Assert.Equal(2, tab.FindAll("a[aria-current=true]").Count);
    }

    [Theory]
    [InlineData(ConnectionDetailKind.Add, "Connect an account", "Adding")]
    [InlineData(ConnectionDetailKind.Group, "Account settings", "Settings")]
    public async Task GroupSettingsAndAddFlowOpenInTheSameDetail(ConnectionDetailKind kind, string label, string content)
    {
        var accounts = new FakeGroup("accounts", "Accounts", "Connect an account", [new("work", "Work", "Outlook")]) { HasSettings = true };
        await using var ui = CreateContext(accounts);

        var tab = Render(ui, kind == ConnectionDetailKind.Add ? ConnectionRoutes.Add("accounts") : ConnectionRoutes.Group("accounts"));

        var detail = tab.Find(".pane-layout__detail");
        Assert.Equal(label, detail.GetAttribute("aria-label"));
        Assert.Equal(content, detail.QuerySelector("[data-owner]")!.TextContent);
        Assert.Equal(kind == ConnectionDetailKind.Add ? "./settings/connections/accounts/add" : "./settings/connections/accounts",
            tab.Find("a[aria-current=true]").GetAttribute("href"));
    }

    [Fact]
    public async Task AnUnknownGroupExplainsAndLeadsBackToTheList()
    {
        PaneDestination? navigated = null;
        await using var ui = CreateContext(new FakeGroup("accounts", "Accounts", "Connect an account", []));

        var tab = Render(ui, ConnectionRoutes.Group("retired"), destination => navigated = destination);

        Assert.Contains("This kind of connection isn't available.", tab.Find(".pane-layout__detail").TextContent);
        await tab.Find(".pane-layout__detail button").ClickAsync(new());
        Assert.Equal(ConnectionRoutes.List, navigated);
    }

    [Fact]
    public async Task OnlyLinksToProvidersWhileTheProvidersSectionIsRegistered()
    {
        await using var ui = CreateContext(new FakeGroup("accounts", "Accounts", "Connect an account", []));
        Assert.Empty(Render(ui, ConnectionRoutes.List).FindAll(".connections-services"));

        await using var withProviders = CreateContext([new FakeGroup("accounts", "Accounts", "Connect an account", [])], providers: true);
        Assert.Equal("./settings/providers", Render(withProviders, ConnectionRoutes.List).Find(".connections-services a").GetAttribute("href"));
    }

    [Fact]
    public async Task AFailedGroupOffersRetryWithoutHidingTheOthers()
    {
        var failing = new FakeGroup("accounts", "Accounts", "Connect an account", [new("work", "Work", "Outlook")]) { Fail = true };
        await using var ui = CreateContext(failing, new FakeGroup("places", "Places", "Save a place", [new("7", "Cabin", "Leavenworth")]));

        var tab = Render(ui, ConnectionRoutes.List);

        Assert.Contains("Accounts are temporarily unavailable.", tab.Find("[data-group=accounts]").TextContent);
        Assert.Single(tab.FindAll("[data-group=places] .connections-group__rows li"));
        failing.Fail = false;
        await tab.Find("[data-group=accounts] button").ClickAsync(new());
        tab.WaitForAssertion(() => Assert.Single(tab.FindAll("[data-group=accounts] .connections-group__rows li")));
    }

    [Theory]
    [InlineData("settings/connections", null, null, false)]
    [InlineData("settings/connections/add", null, null, true)]
    [InlineData("settings/connections/accounts", "accounts", null, false)]
    [InlineData("settings/connections/accounts/work", "accounts", "work", false)]
    [InlineData("settings/connections/accounts/add", "accounts", null, true)]
    [InlineData("settings/connections/accounts/~YWRk", "accounts", "add", false)]
    [InlineData("settings/connections/accounts/~QURE", "accounts", "ADD", false)]
    public void ConnectionRoutesRoundTripThroughPaneRoutes(string path, string? group, string? item, bool add)
    {
        var routes = new PaneRoutes([new SettingsPaneView([new ConnectionsSection()])]);
        var destination = group is null ? add ? ConnectionRoutes.Chooser : ConnectionRoutes.List
            : add ? ConnectionRoutes.Add(group)
            : item is null ? ConnectionRoutes.Group(group)
            : ConnectionRoutes.Item(group, item);

        Assert.Equal("./" + path, routes.Href(destination));
        Assert.Equal(destination, routes.Match(path));
        Assert.Equal("./" + path, ConnectionRoutes.Href(destination));
    }

    [Fact]
    public void AnEncodedAccountAliasRoundTripsAndTheOldSettingsRoutesAreGone()
    {
        var routes = new PaneRoutes([new SettingsPaneView([new ConnectionsSection()])]);
        var alias = ConnectionRoutes.Item("accounts", "a b/ü");

        var href = routes.Href(alias)!;

        Assert.StartsWith("./settings/connections/accounts/~", href);
        Assert.Equal(alias, routes.Match(href[2..]));
        Assert.Equal(ConnectionRoutes.Read(alias), ("accounts", new ConnectionSelection(ConnectionDetailKind.Row, "a b/ü")));
        foreach (var old in new[] { "settings/accounts", "settings/accounts/add", "settings/news", "settings/weather", "settings/weather/7",
            "settings/traffic-cameras" })
            Assert.Null(routes.Match(old));
    }

    private static BunitContext CreateContext(params FakeGroup[] groups) => CreateContext(groups, providers: false);

    private static BunitContext CreateContext(FakeGroup[] groups, bool providers)
    {
        var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ISettingsSection[] sections = providers
            ? [new ConnectionsSection(), new TayOs.Components.Panes.Providers.ProvidersSection()]
            : [new ConnectionsSection()];
        var failures = Substitute.For<IPaneFailures>();
        failures.IsTransient(Arg.Any<Exception>()).Returns(call => call.Arg<Exception>() is TimeoutException);
        ui.Services.AddLogging()
            .AddSingleton(new PaneRoutes([new SettingsPaneView(sections)]))
            .AddSingleton<IEnumerable<ISettingsSection>>(sections)
            .AddSingleton(failures)
            .AddSingleton(new ConnectionGroups(groups))
            .AddSingleton<IOwnerChanges>(new FakeOwnerChanges(OwnerId));
        ui.AddCurrentUser(OwnerId);
        return ui;
    }

    private static IRenderedComponent<CascadingValue<PaneNavigation>> Render(BunitContext ui, PaneDestination destination,
        Action<PaneDestination>? navigate = null, string? confirmation = null) =>
        ui.Render<CascadingValue<PaneNavigation>>(parameters => parameters
            .Add(cascade => cascade.Value, new(destination,
                EventCallback.Factory.Create<PaneDestination>(new object(), target => navigate?.Invoke(target))))
            .AddChildContent<ConnectionsTab>(tab => tab.Add(component => component.Context,
                new PaneViewContext([], null, default, default) { ConnectionAddConfirmation = confirmation })));

    private sealed class FakeGroup(string id, string title, string? addLabel, IReadOnlyList<ConnectionRow> rows) : IConnectionGroup
    {
        public static readonly ChangeTopic Topic = ChangeTopic.Account();
        public bool HasSettings { get; init; }
        public bool Fail { get; set; }
        public IReadOnlyList<ConnectionRow> Rows { get; set; } = rows;
        public string Id => id;
        public string Title => title;
        public string Icon => title[..1];
        public IReadOnlyList<ChangeTopic> ChangeTopics => [Topic];
        public ConnectionDetail? AddAction => addLabel is null ? null : new(addLabel, [Owner("add", "Adding")]);
        public string? AddDescription { get; init; }
        public ConnectionDetail? GroupDetail => HasSettings ? new("Account settings", [Owner("settings", "Settings")]) : null;
        public IReadOnlyList<PaneControl> RowDetail(string itemId) => [Owner($"row-{itemId}", $"Row {itemId}")];

        public PaneDetailPresentation Presentation(ConnectionSelection selection) =>
            selection.Kind == ConnectionDetailKind.Row ? PaneDetailPresentation.TallSheet : PaneDetailPresentation.Sheet;

        public Task<ConnectionGroupRows> ReadAsync(ITayOsUser user, PaneViewContext context, CancellationToken ct) =>
            Fail ? Task.FromException<ConnectionGroupRows>(new TimeoutException()) : Task.FromResult(ConnectionGroupRows.Saved(Rows));

        private static PaneControl Owner(string id, string text) =>
            PaneControl.For<OwnerText, string>(id, PaneRegion.Detail, text);
    }

    private sealed class OwnerText : PaneControlComponent<string>
    {
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "p");
            builder.AddAttribute(1, "data-owner", true);
            builder.AddContent(2, Model);
            builder.CloseElement();
        }
    }
}
