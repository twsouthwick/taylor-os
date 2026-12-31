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
public sealed class AccountSetupBrowserTests(ChromiumFixture chromium, AccountSetupBrowserTests.Host host)
    : IClassFixture<ChromiumFixture>, IClassFixture<AccountSetupBrowserTests.Host>
{
    private static readonly AccountProvider Source = new("Fixture Calendar", "/unused/connect",
        [new(TestAccountProviders.CalendarRead, ["calendar.read"]), new(TestAccountProviders.CalendarWrite, ["calendar.write"])],
        ["openid"]);
    private static readonly AccountProvider Other = new("Fixture Mail", "/unused/other",
        [new(TestAccountProviders.MailRead, ["mail.read"])], ["openid"]);

    [BrowserTheory]
    [InlineData(390, "material")]
    [InlineData(1280, "material")]
    [InlineData(390, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(390, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task AddConnectionOpensTheOwnersChoicesInTheirDesign(int width, string style)
    {
        // Arrange
        UseUnavailableMailProvider(style);
        await using var context = await OpenAsync(width, "/connections");
        var page = context.Pages.Single();

        // Act
        await page.GetByRole(AriaRole.Link, new() { Name = "Add connection", Exact = true }).PressAsync("Enter");

        // Assert
        await Expect(page.Locator("html")).ToHaveAttributeAsync("data-design", style);
        await Expect(Chooser(page)).ToBeVisibleAsync();
        if (width < 1280)
            await Expect(page.Locator(".pane-layout__detail:popover-open .pane-layout__sheet-title")).ToBeFocusedAsync();
    }

    [BrowserTheory]
    [InlineData(390, "material")]
    [InlineData(1280, "material")]
    [InlineData(390, "fluent")]
    [InlineData(1280, "fluent")]
    [InlineData(390, "cupertino")]
    [InlineData(1280, "cupertino")]
    public async Task ConnectingAnAccountFromTheChoicesShowsUnavailableProviders(int width, string style)
    {
        // Arrange
        UseUnavailableMailProvider(style);
        await using var context = await OpenAsync(width, "/connections");
        var page = context.Pages.Single();
        await page.GetByRole(AriaRole.Link, new() { Name = "Add connection", Exact = true }).PressAsync("Enter");
        var chooser = Chooser(page);
        await chooser.WaitForAsync();

        // Act
        await chooser.GetByRole(AriaRole.Link, new() { Name = "Connect an account Bring in mail, calendars or tasks." }).PressAsync("Enter");

        // Assert
        await Expect(page).ToHaveURLAsync(Url("/connections/accounts/add?fromChooser=true"));
        var unavailable = page.Locator(".connect-account__tile").Filter(new() { HasText = "Fixture personal mail" });
        await Expect(unavailable).ToContainTextAsync("New connections are not configured on this server.");
        await Expect(unavailable.GetByRole(AriaRole.Radio)).ToBeDisabledAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Continue to Fixture Calendar sign-in" })).ToBeEnabledAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));
    }

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task GetStartedOpensAccountSetupWithoutListingAccounts(int width)
    {
        // Arrange
        UseAccountsFor("/");
        await using var context = await OpenAsync(width, "/");
        var page = context.Pages.Single();
        var gettingStarted = await page.GetByRole(AriaRole.Heading, new() { Name = "Get started", Level = 2 }).IsVisibleAsync();

        // Act
        await page.GetByRole(AriaRole.Link, new() { Name = "Add account", Exact = true }).PressAsync("Enter");

        // Assert
        Assert.True(gettingStarted);
        await Expect(page.Locator("#add-account-heading")).ToBeVisibleAsync();
        await Expect(page.Locator(".account-card")).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [InlineData(375, "/", "Add account")]
    [InlineData(1280, "/", "Add account")]
    [InlineData(375, "/connections", "Connect an account")]
    [InlineData(1280, "/connections", "Connect an account")]
    [InlineData(375, "/calendar", "Connect an account")]
    [InlineData(1280, "/calendar", "Connect an account")]
    public async Task OpeningSetupFromTheKeyboardFocusesItsHeadingOrSheetTitle(int width, string path, string launcher)
    {
        // Arrange
        UseAccountsFor(path);
        await using var context = await OpenAsync(width, path);
        var page = context.Pages.Single();

        // Act
        await page.GetByRole(AriaRole.Link, new() { Name = launcher, Exact = true }).PressAsync("Enter");

        // Assert
        // A narrow window opens the add flow as a full-height sheet over the pane, which focuses the sheet's title.
        // A wide one shows it beside the list and focuses its heading.
        await Expect(page.Locator("#add-account-heading")).ToBeVisibleAsync();
        await Expect(width < 1280 ? page.Locator(".pane-layout__detail:popover-open .pane-layout__sheet-title") : page.Locator("#add-account-heading"))
            .ToBeFocusedAsync();
    }

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task AnOAuthReturnAddressSavedForSettingsStillOpensConnections(int width)
    {
        // Arrange
        UseAccountsFor("/connections");
        await using var context = await OpenAsync(width, path: null);
        var page = context.Pages.Single();
        // An OAuth return address saved before Connections had its own destination still opens it.
        var callback = Url("/settings/connections/accounts?accounts=connected");

        // Act
        await page.GotoAsync(callback);

        // Assert
        await Expect(page).ToHaveURLAsync(callback);
        await Expect(page.GetByText("Account connected. Data appears after the first sync.")).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Dashboard: Connections", Level = 1 })).ToBeAttachedAsync();
    }

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task ConnectionsSetupFitsAndTabsPastCancelToTheFirstProvider(int width)
    {
        // Arrange
        UseAccountsFor("/connections");
        await using var context = await OpenAsync(width, "/connections");
        var page = context.Pages.Single();
        await OpenSetupAsync(page, "Connect an account");

        // Act
        var closeFocused = false;
        if (width < 1280)
        {
            await page.Keyboard.PressAsync("Tab");
            closeFocused = await IsFocusedAsync(page.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }));
        }
        await page.Keyboard.PressAsync("Tab");
        var cancelFocused = await IsFocusedAsync(page.GetByRole(AriaRole.Link, new() { Name = "Cancel", Exact = true }));
        await page.Keyboard.PressAsync("Tab");
        await page.Keyboard.PressAsync("Space");

        // Assert
        Assert.Equal(width < 1280, closeFocused);
        Assert.True(cancelFocused);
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
        await Expect(page.Locator(".pane-sidebar").GetByRole(AriaRole.Link, new() { Name = "Accounts", Exact = true, IncludeHidden = true }))
            .ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task CalendarSetupOffersOnlyTheCalendarProviderWithReadAccessSelected(int width)
    {
        // Arrange
        UseAccountsFor("/calendar");
        await using var context = await OpenAsync(width, "/calendar");
        var page = context.Pages.Single();

        // Act
        await page.GetByRole(AriaRole.Link, new() { Name = "Connect an account", Exact = true }).PressAsync("Enter");

        // Assert
        await Expect(page.Locator("#add-account input[name=connect-provider]")).ToHaveCountAsync(1);
        await Expect(page.Locator("#add-account input[name='access.calendar.read'][value='calendar.read']")).ToBeCheckedAsync();
        await Expect(page.Locator("#add-account input[name='access.calendar.read'][value='calendar.write']")).Not.ToBeCheckedAsync();
    }

    [BrowserTheory]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task SetupWithoutProvidersExplainsThatNoneAreConfigured(int width)
    {
        // Arrange
        UseAccountsFor("/connections/accounts/add");
        await using var context = await OpenAsync(width, path: null);
        var page = context.Pages.Single();

        // Act
        await page.GotoAsync(Url("/connections/accounts/add"));

        // Assert
        await Expect(page.Locator("#add-account [role=status]")).ToContainTextAsync("No account providers are configured");
        await Expect(page.Locator("#add-account form")).ToHaveCountAsync(0);
    }

    [BrowserTheory]
    [InlineData(375, "/", "Add account", "/get-started#dashboard-heading")]
    [InlineData(1280, "/", "Add account", "/get-started#dashboard-heading")]
    [InlineData(375, "/connections", "Connect an account", "/connections#dashboard-heading")]
    [InlineData(1280, "/connections", "Connect an account", "/connections#dashboard-heading")]
    [InlineData(375, "/calendar", "Connect an account", "/calendar#dashboard-heading")]
    [InlineData(1280, "/calendar", "Connect an account", "/calendar#dashboard-heading")]
    [InlineData(375, "/connections/accounts/add", null, "/connections#dashboard-heading")]
    [InlineData(1280, "/connections/accounts/add", null, "/connections#dashboard-heading")]
    public async Task CancelReturnsToTheOriginatingPaneAndFocusesItsHeading(int width, string path, string? launcher, string destination)
    {
        // Arrange
        UseAccountsFor(path);
        await using var context = await OpenAsync(width, path);
        var page = context.Pages.Single();
        if (launcher is not null)
            await OpenSetupAsync(page, launcher);

        // Act
        await page.GetByRole(AriaRole.Link, new() { Name = "Cancel", Exact = true }).PressAsync("Enter");

        // Assert
        await Expect(page).ToHaveURLAsync(Url(destination));
        await Expect(page.Locator("#dashboard-heading")).ToBeFocusedAsync();
        await Expect(page.Locator("#add-account")).ToHaveCountAsync(0);
    }

    private void UseUnavailableMailProvider(string style)
    {
        var designs = new FakeDesignStyles();
        designs.Save(Guid.Parse(FixtureAuthentication.Owner), style);
        host.Use([Source], [], designs,
        [
            Other with
            {
                ProviderId = "fixture-mail",
                AccountTypeHint = "Fixture personal mail",
                UnavailableReason = "New connections are not configured on this server.",
            },
        ]);
    }

    // Get started appears before any account is saved; the add page without a launcher shows that no provider is configured.
    private void UseAccountsFor(string path) => host.Use(
        path.EndsWith("/add", StringComparison.Ordinal) ? [] : [Source, Other],
        path == "/" ? [] : [Saved("first", Other), Saved("second", Source)]);

    private async Task<IBrowserContext> OpenAsync(int width, string? path)
    {
        var context = await chromium.NewContextAsync(new() { ViewportSize = new() { Width = width, Height = 850 } });
        await context.ServeSubresourcesAsync(host.Origin);
        var page = await context.NewPageAsync();
        if (path is not null)
        {
            await page.GotoAsync(Url(path));
            await page.WaitForDashboardNavigationReadyAsync();
        }
        return context;
    }

    private static async Task OpenSetupAsync(IPage page, string launcher)
    {
        await page.GetByRole(AriaRole.Link, new() { Name = launcher, Exact = true }).PressAsync("Enter");
        await page.Locator("#add-account-heading").WaitForAsync();
        await page.WaitForFunctionAsync("() => document.activeElement?.matches('#add-account-heading, .pane-layout__sheet-title')");
    }

    private static Task<bool> IsFocusedAsync(ILocator element) => element.EvaluateAsync<bool>("element => element === document.activeElement");

    private static ILocator Chooser(IPage page) => page.GetByRole(AriaRole.Region, new() { Name = "What do you want to bring in?" });

    private string Url(string path) => new Uri(host.Origin, path).AbsoluteUri;

    private static PaneAccount Saved(string alias, AccountProvider provider) =>
        new(alias, $"Fixture {alias}", provider.Label, $"/unused/{alias}/change", $"/unused/{alias}/remove",
            MailAccountAccess.Read, provider);

    /// <summary>
    /// Serves the dashboard once for the class. Each test chooses the providers, saved accounts and design the fixture owner
    /// sees; xUnit runs a class's tests one at a time, so they don't share that state concurrently.
    /// </summary>
    public sealed class Host : IAsyncLifetime
    {
        private WebApplication? _app;

        internal FixtureAccounts Accounts { get; } = new();
        internal FakeDesignStyles? Designs { get; private set; }
        internal Uri Origin => new(_app!.Urls.Single());

        internal void Use(AccountProvider[] providers, PaneAccount[] accounts, FakeDesignStyles? designs = null,
            AccountProvider[]? unavailable = null)
        {
            Accounts.Providers = providers;
            Accounts.Accounts = accounts;
            Accounts.UnavailableProviders = unavailable ?? [];
            Designs = designs;
        }

        public async Task InitializeAsync() => _app = await StartAsync(this);

        public async Task DisposeAsync()
        {
            if (_app is not null)
                await _app.DisposeAsync();
        }
    }

    private static async Task<WebApplication> StartAsync(Host host)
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
            .AddPaneView<TodayPaneView>().AddPaneView<OnboardingPaneView>().AddPaneView<FixtureCalendarView>()
            .AddPaneView<TayOs.Components.Panes.Settings.ConnectionsPaneView>().AddSettingsSection<AccountsSection>()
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
            user.Features.Set<IAccountsPaneSource>(host.Accounts);
            user.Features.Set(ownerChanges);
            user.Features.Set(ownerProviders);
            user.Features.Set(jobs);
            user.Features.Set(logs);
            if (host.Designs is { } designs)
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

    internal sealed class FixtureAccounts : IAccountsPaneSource
    {
        public AccountProvider[] Providers { get; set; } = [];
        public PaneAccount[] Accounts { get; set; } = [];
        public IReadOnlyList<AccountProvider> EnabledProviders => Providers;
        public IReadOnlyList<AccountProvider> UnavailableProviders { get; set; } = [];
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
