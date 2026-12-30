using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Playwright;
using NSubstitute;
using TayOs.Components;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.Onboarding;
using TayOs.Components.Panes.Today;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
[Trait("Browser", "Chromium")]
public sealed class AccountSetupBrowserTests
{
    private static readonly AccountProvider Source = new("Fixture Calendar", "/unused/connect",
        [new(ConnectedAccountAccess.CalendarRead, ["calendar.read"]), new(ConnectedAccountAccess.CalendarWrite, ["calendar.write"])],
        ["openid"]);
    private static readonly AccountProvider Other = new("Fixture Mail", "/unused/other",
        [new(ConnectedAccountAccess.MailRead, ["mail.read"])], ["openid"]);

    [BrowserTheory]
    [InlineData(390, "material")]
    [InlineData(1280, "material")]
    [InlineData(390, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(390, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task AddConnectionOpensOwnerChoicesAndShowsUnavailableProviders(int width, string style)
    {
        // Arrange
        var designs = new FakeDesignStyles();
        designs.Save(Guid.Parse(FixtureAuthentication.Owner), style);
        var accounts = new FixtureAccounts
        {
            Providers = [Source],
            UnavailableProviders = [Other with
            {
                ProviderId = "fixture-mail",
                AccountTypeHint = "Fixture personal mail",
                UnavailableReason = "New connections are not configured on this server.",
            }],
        };
        await using var app = await StartAsync(accounts, designs);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        var origin = new Uri(app.Urls.Single());
        await page.Context.ServeSubresourcesAsync(origin);

        // Act
        await page.GotoAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
        await page.WaitForDashboardNavigationReadyAsync();

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await page.GetByRole(AriaRole.Link, new() { Name = "Add connection", Exact = true }).PressAsync("Enter");
        var chooser = page.GetByRole(AriaRole.Region, new() { Name = "What do you want to bring in?" });
        await Expect(chooser).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Navigation, new() { Name = "Manage sections" })).ToBeHiddenAsync();
        if (width < 1280)
            await Expect(page.Locator(".pane-layout__detail:popover-open .pane-layout__sheet-title")).ToBeFocusedAsync();
        await chooser.GetByRole(AriaRole.Link, new() { Name = "Connect an account Bring in mail, calendars or tasks." }).PressAsync("Enter");

        await Expect(page).ToHaveURLAsync(new Uri(origin, "/settings/connections/accounts/add?fromChooser=true").AbsoluteUri);
        var unavailable = page.Locator(".connect-account__tile").Filter(new() { HasText = "Fixture personal mail" });
        await Expect(unavailable).ToContainTextAsync("New connections are not configured on this server.");
        await Expect(unavailable.GetByRole(AriaRole.Radio)).ToBeDisabledAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Continue to Fixture Calendar sign-in" })).ToBeEnabledAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));
    }

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task SetupFitsAndSupportsKeyboardEntryAndCancel(int width)
    {
        // Arrange
        var accounts = new FixtureAccounts { Providers = [Source, Other] };
        await using var app = await StartAsync(accounts);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = BrowserTheoryAttribute.Executable! });
        var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        var origin = new Uri(app.Urls.Single());
        await page.Context.ServeSubresourcesAsync(origin);

        // Act
        await page.GotoAsync(new Uri(origin, "/").AbsoluteUri);

        // Assert
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Get started", Level = 2 })).ToBeVisibleAsync();
        await EnterSetupAsync(page, "Add account", width);
        await Expect(page.Locator(".account-card")).ToHaveCountAsync(0);
        await CancelAsync(page, origin, "/get-started#dashboard-heading");

        accounts.Accounts = [Saved("first", Other), Saved("second", Source)];
        var callback = new Uri(origin, "/settings/connections/accounts?accounts=connected").AbsoluteUri;
        await page.GotoAsync(callback);
        await Expect(page).ToHaveURLAsync(callback);
        await Expect(page.GetByText("Account connected. Data appears after the first sync.")).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard: Manage", Level = 1 })).ToBeAttachedAsync();

        await page.GotoAsync(new Uri(origin, "/settings/connections").AbsoluteUri);
        await Expect(page.Locator(".pane-sidebar").GetByRole(AriaRole.Link, new() { Name = "Accounts", Exact = true, IncludeHidden = true }))
            .ToHaveCountAsync(0);
        await EnterSetupAsync(page, "Connect an account", width);
        if (width < 1280)
        {
            await page.Keyboard.PressAsync("Tab");
            await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true })).ToBeFocusedAsync();
        }
        await page.Keyboard.PressAsync("Tab");
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "Cancel", Exact = true })).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Tab");
        await page.Keyboard.PressAsync("Space");
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Continue to Fixture Calendar sign-in" })).ToBeEnabledAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));
        Assert.True(await page.Locator("#add-account").EvaluateAsync<bool>(
            """
            element => {
                const parent = getComputedStyle(element.parentElement);
                const content = element.parentElement.clientWidth - parseFloat(parent.paddingLeft) - parseFloat(parent.paddingRight);
                return element.getBoundingClientRect().width >= content - 1;
            }
            """));
        await CancelAsync(page, origin, "/settings/connections#dashboard-heading");

        await page.GotoAsync(new Uri(origin, "/calendar").AbsoluteUri);
        await EnterSetupAsync(page, "Connect an account", width);
        await Expect(page.Locator("#add-account input[name=connect-provider]")).ToHaveCountAsync(1);
        await Expect(page.Locator("#add-account input[name=calendarAccess][value='2']")).ToBeCheckedAsync();
        await Expect(page.Locator("#add-account input[name=calendarAccess][value='8']")).Not.ToBeCheckedAsync();
        await CancelAsync(page, origin, "/calendar#dashboard-heading");

        accounts.Providers = [];
        await page.GotoAsync(new Uri(origin, "/settings/connections/accounts/add").AbsoluteUri);
        await Expect(page.Locator("#add-account [role=status]")).ToContainTextAsync("No account providers are configured");
        await Expect(page.Locator("#add-account form")).ToHaveCountAsync(0);
        await CancelAsync(page, origin, "/settings/connections#dashboard-heading");
    }

    private static async Task EnterSetupAsync(IPage page, string label, int width)
    {
        await page.WaitForDashboardNavigationReadyAsync();
        var launcher = page.GetByRole(AriaRole.Link, new() { Name = label, Exact = true });
        await launcher.PressAsync("Enter");
        // A narrow window opens the add flow as a full-height sheet over Connections, which focuses the sheet's title.
        // A wide one shows it beside the list and focuses its heading.
        await Expect(page.Locator("#add-account-heading")).ToBeVisibleAsync();
        await Expect(width < 1280 ? page.Locator(".pane-layout__detail:popover-open .pane-layout__sheet-title") : page.Locator("#add-account-heading"))
            .ToBeFocusedAsync();
    }

    private static async Task CancelAsync(IPage page, Uri origin, string destination)
    {
        await page.WaitForDashboardNavigationReadyAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Cancel", Exact = true }).PressAsync("Enter");
        await Expect(page).ToHaveURLAsync(new Uri(origin, destination).AbsoluteUri);
        await Expect(page.Locator("#dashboard-heading")).ToBeFocusedAsync();
        await Expect(page.Locator("#add-account")).ToHaveCountAsync(0);
    }

    private static PaneAccount Saved(string alias, AccountProvider provider) =>
        new(alias, $"Fixture {alias}", provider.Label, $"/unused/{alias}/change", $"/unused/{alias}/remove",
            ConnectedAccountAccess.MailRead, provider);

    private static async Task<WebApplication> StartAsync(FixtureAccounts accounts, FakeDesignStyles? designs = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(App).Assembly.GetName().Name,
            EnvironmentName = "Development",
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0").UseStaticWebAssets();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddAuthentication("fixture").AddScheme<AuthenticationSchemeOptions, FixtureAuthentication>("fixture", _ => { });
        builder.Services.AddAuthorizationBuilder().AddPolicy(OwnerIdentity.Policy, policy => policy.RequireAuthenticatedUser());
        builder.Services.AddAntiforgery();
        builder.Services.AddPaneNotifications()
            .AddPaneView<TodayPaneView>().AddPaneView<OnboardingPaneView>().AddPaneView<FixtureCalendarView>().AddPaneView<ManagePaneView>()
            .AddSettingsSection<TayOs.Components.Panes.Settings.ConnectionsSection>().AddSettingsSection<AccountsSection>()
            .AddScoped<ConnectionGroups>().AddSingleton<IConnectionGroup, AccountConnectionGroup>();
        var calendars = Substitute.For<ICalendarPaneSource>();
        calendars.ReadAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<CalendarAccount>());
        var changes = Substitute.For<IOwnerChanges>();
        changes.Watch(Arg.Any<ChangeTopic>()).Returns(NullChangeToken.Singleton);
        var ownerChanges = Substitute.For<IUserChanges>();
        ownerChanges.Watch(Arg.Any<ChangeTopic>()).Returns(NullChangeToken.Singleton);
        var providers = new AccountPaneProviders(new Dictionary<string, AccountProvider>
        {
            ["fixture-calendar"] = Source,
            ["fixture-mail"] = Other,
        });
        var ownerProviders = Substitute.For<IUserProviders>();
        ownerProviders.ListAsync(Arg.Any<CancellationToken>()).Returns(
            [.. providers.ById.Select(pair => new IntegrationProviderChoice(new(pair.Key, pair.Value.Label), true))]);
        var jobs = Substitute.For<IAgentOrchestratorService>();
        var logs = Substitute.For<IJobLogReader>();
        builder.Services.AddFixtureUsers(() =>
        {
            var user = new FixtureUser();
            user.Features.Set(calendars);
            user.Features.Set<IAccountsPaneSource>(accounts);
            user.Features.Set(ownerChanges);
            user.Features.Set(ownerProviders);
            user.Features.Set(jobs);
            user.Features.Set(logs);
            if (designs is not null)
                user.Features.Set(designs.For(user.Id));
            return user;
        });
        builder.Services.AddSingleton(changes)
            .AddSingleton(providers)
            .AddSingleton(new TodayPaneFeatures(false, false, false))
            .AddSingleton(TimeProvider.System).AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseFixtureUser();
        app.UseAntiforgery();
        app.MapStaticAssets();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        try
        {
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private sealed class FixtureAccounts : IAccountsPaneSource
    {
        public AccountProvider[] Providers { get; set; } = [];
        public PaneAccount[] Accounts { get; set; } = [];
        public IReadOnlyList<AccountProvider> EnabledProviders => Providers;
        public IReadOnlyList<AccountProvider> UnavailableProviders { get; init; } = [];
        public Task<PaneAccount[]> ListAsync(CancellationToken ct) => Task.FromResult(Accounts);
    }

    // Keep the originating pane visible to test an intent when the fixture has no calendar grants.
    private sealed class FixtureCalendarView : ControlPaneView<CalendarTab>, IPaneView
    {
        private readonly CalendarPaneView _calendar = new();
        public override string Id => _calendar.Id;
        public override string Title => _calendar.Title;
        public override string Icon => _calendar.Icon;
        public AccountSetupIntent AccountSetup => _calendar.AccountSetup;
    }

    private sealed class FixtureUser : ITayOsUser
    {
        public TayOsUser User { get; } = TayOsUser.FromAuthenticatedPrincipal(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(TayOsUser.OwnerClaimType, FixtureAuthentication.Owner)], "fixture")))!;
        public Guid Id => User.Id;
        public IFeatureCollection Features { get; } = new FeatureCollection();
        public IChangeToken ChangeToken => NullChangeToken.Singleton;
    }

    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public static readonly string Owner = Guid.NewGuid().ToString("D");
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerIdentity.ClaimType, Owner)], Scheme.Name)), Scheme.Name)));
    }
}
