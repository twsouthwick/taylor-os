using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Accounts;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Onboarding;
using TayOs.Components.Panes.Weather;
using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Onboarding;

[Trait("Category", "Unit")]
public sealed class OnboardingTabTests
{
    private static readonly IntegrationProvider AccountIntegration = new("fixture-account", "Fixture connections");
    private static readonly IntegrationProvider FeedIntegration = new("fixture-feeds", "Fixture feeds")
        { SetupCapabilities = [typeof(IFeedEntriesFeature)] };
    private static readonly IntegrationProvider PlaceIntegration = new("fixture-places", "Fixture places")
        { SetupCapabilities = [typeof(TayOs.Weather.IWeatherPlaceSearch)] };

    [Fact]
    public async Task AnEmptyOwnerGetsAFirstStepAndDirectSetupLinksForEnabledSources()
    {
        await using var fixture = new Fixture(new(AccountIntegration, true), new(FeedIntegration, true), new(PlaceIntegration, true));

        var pane = fixture.Render();

        Assert.Equal(["Get started", "Welcome to Taylor OS", "Connect an account", "Follow a news feed", "Save a weather place"],
            pane.FindAll("h2, h3").Select(heading => heading.TextContent.Trim()));
        Assert.Equal("0 sources added", pane.Find(".onboarding-progress").TextContent.Trim());
        Assert.Equal("Add account", pane.Find("a[data-action=primary]").TextContent.Trim());
        Assert.Equal(["./settings/connections/accounts/add?returnTo=get-started", "./settings/connections/news/add", "./settings/connections/weather/add"],
            pane.FindAll(".onboarding-cards a").Select(link => link.GetAttribute("href")));
        Assert.Empty(pane.FindAll(".onboarding-welcome a"));
    }

    [Fact]
    public async Task OnboardingLinksToSourceSetupWithoutChangingProviderChoices()
    {
        await using var fixture = new Fixture(new(FeedIntegration, false), new(new("unrelated", "Unrelated"), false));
        var pane = fixture.Render();
        var card = pane.Find(".onboarding-cards section");

        Assert.Equal("./settings/connections/news/add", card.QuerySelector("a")!.GetAttribute("href"));
        Assert.Single(pane.FindAll(".onboarding-cards section"));
        Assert.DoesNotContain("Unrelated", pane.Markup);

        Assert.Empty(card.QuerySelectorAll("button"));
        await fixture.Providers.DidNotReceive().SetEnabledAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PausedAndReconnectNeededAccountsOfferItemRecovery()
    {
        await using var fixture = new Fixture(new IntegrationProviderChoice(AccountIntegration, false));
        fixture.User.Features.SetKeyed("offline", new AccountProviderUnavailable("offline", AccountIntegration.Id,
            "Saved account", ConnectedAccountAccess.MailRead) { ResumeRequired = true });
        fixture.User.Features.SetKeyed("repair", BoundAccount("repair", "Account needing repair"));
        var reconnect = new WorkItemProgress("sample-job", "fixture", "Sync", WorkItemStatus.Reconnect, 0, "",
            DateTimeOffset.UnixEpoch, [], []) { ConnectionAlias = "repair" };

        var pane = fixture.Render(new([reconnect], null, default, default));

        Assert.Equal("2 sources added", pane.Find(".onboarding-progress").TextContent.Trim());
        var offline = pane.Find("section[aria-labelledby=onboarding-recover-offline]");
        Assert.Contains("This saved account is paused", offline.TextContent);
        Assert.Empty(offline.QuerySelectorAll("button"));
        Assert.Equal("./settings/connections/accounts/offline", offline.QuerySelector("a")!.GetAttribute("href"));
        Assert.Equal("./settings/connections/accounts/repair",
            pane.Find("section[aria-labelledby=onboarding-recover-repair] a").GetAttribute("href"));

        await pane.InvokeAsync(() =>
        {
            fixture.User.Features.SetKeyed("offline", BoundAccount("offline", "Saved account"));
            fixture.Changes.Publish(fixture.User.Id, ChangeTopic.Account());
        });
        pane.WaitForAssertion(() => Assert.Empty(pane.FindAll("#onboarding-recover-offline")));
        Assert.Contains("2 sources added", pane.Find(".onboarding-progress").TextContent);

        var completed = reconnect with { Status = WorkItemStatus.Completed, UpdatedAt = reconnect.UpdatedAt.AddMinutes(1) };
        pane.Render(parameters => parameters.Add(tab => tab.Context, new PaneViewContext([reconnect, completed], null, default, default)));
        Assert.Empty(pane.FindAll("#onboarding-recover-repair"));

        static IConnectedAccount BoundAccount(string alias, string displayName)
        {
            var account = Substitute.For<IConnectedAccount>();
            account.Alias.Returns(alias);
            account.DisplayName.Returns(displayName);
            account.Provider.Returns(new AccountProviderKind(AccountIntegration.Id, AccountIntegration.DisplayName));
            account.Features.Returns(new FeatureCollection());
            return account;
        }
    }

    [Fact]
    public async Task AnOwnerChangeUpdatesProgressAndOnlyConfirmedAvailabilityOffersToday()
    {
        await using var fixture = new Fixture(new IntegrationProviderChoice(FeedIntegration, true));
        var pane = fixture.Render();

        await pane.InvokeAsync(() =>
        {
            fixture.User.Features.SetKeyed("saved-feed", Substitute.For<IFeedSource>());
            fixture.Changes.Publish(fixture.User.Id, ChangeTopic.FeedSources);
        });

        pane.WaitForAssertion(() => Assert.Equal("1 source added", pane.Find(".onboarding-progress").TextContent.Trim()));
        Assert.Empty(pane.FindAll(".onboarding-welcome a"));
        pane.Render(parameters => parameters.Add(tab => tab.Context,
            new PaneViewContext([], null, default, default) { DefaultPaneConfirmed = true }));
        var ready = pane.Find(".onboarding-welcome a[data-action=primary]");
        Assert.Equal("Go to Today", ready.TextContent.Trim());
        Assert.Equal("./today", ready.GetAttribute("href"));
        Assert.Equal("http://localhost/", fixture.Ui.Services.GetRequiredService<NavigationManager>().Uri);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public BunitContext Ui { get; } = new();
        public TestCurrentUser User { get; }
        public FakeOwnerChanges Changes { get; } = new(Guid.NewGuid());
        public IUserProviders Providers { get; } = Substitute.For<IUserProviders>();

        public Fixture(params IntegrationProviderChoice[] choices)
        {
            User = new(Changes.Owner, Changes);
            Providers.ListAsync(Arg.Any<CancellationToken>())
                .Returns(_ => (IReadOnlyList<IntegrationProviderChoice>)choices);
            Providers.SetEnabledAsync(Arg.Any<string>(), true, Arg.Any<CancellationToken>()).Returns(call =>
            {
                var index = Array.FindIndex(choices, choice => choice.Provider.Id == call.Arg<string>());
                choices[index] = choices[index] with { Enabled = true };
                return Task.CompletedTask;
            });
            User.Features.Set(Providers);
            var places = Substitute.For<TayOs.Weather.IUserWeatherPlaces>();
            places.ListAsync(Arg.Any<CancellationToken>()).Returns([]);
            User.Features.Set(places);

            ISettingsSection[] sections =
            [
                new AccountsSection(new(new Dictionary<string, AccountProvider>
                {
                    [AccountIntegration.Id] = new(AccountIntegration.DisplayName, "/fixture/connect", [], [])
                })),
                new NewsSourcesSection(),
                new WeatherPlacesSection()
            ];
            Ui.Services.AddSingleton(new PaneRoutes([new TayOs.Components.Panes.Today.TodayPaneView(), new OnboardingPaneView(),
                new SettingsPaneView(sections)]));
            foreach (var section in sections)
                Ui.Services.AddSingleton(section);
            Ui.Services.AddSingleton(Substitute.For<IPaneFailures>());
            Ui.Services.AddCascadingValue<ITayOsUser>(_ => User);
            Ui.Services.AddCascadingValue(_ => new PaneNavigation(new("get-started"), default));
            Ui.JSInterop.Mode = JSRuntimeMode.Loose;
        }

        public IRenderedComponent<OnboardingTab> Render(PaneViewContext? context = null) =>
            Ui.Render<OnboardingTab>(parameters => parameters.Add(tab => tab.Title, "Get started")
                .Add(tab => tab.Context, context ?? new([], null, default, default)));

        public ValueTask DisposeAsync() => Ui.DisposeAsync();
    }
}
