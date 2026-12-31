using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class OptionsGatingTests
{
    private const string AccountsOrigin = "https://accounts.example.test";

    [Theory]
    [InlineData(null, null, null, null, null, false)]
    [InlineData(null, "common", null, "synthetic-secret", AccountsOrigin, false)]
    [InlineData("5fbae74a-af4a-4a65-a481-941aaf461bf8", null, null, "synthetic-secret", AccountsOrigin, false)]
    [InlineData("5fbae74a-af4a-4a65-a481-941aaf461bf8", "common", null, null, AccountsOrigin, false)]
    [InlineData("5fbae74a-af4a-4a65-a481-941aaf461bf8", "organizations", "https://login.microsoftonline.com/consumers", "synthetic-secret", AccountsOrigin, false)]
    [InlineData("5fbae74a-af4a-4a65-a481-941aaf461bf8", "common", null, "synthetic-secret", "http://accounts.example.test", false)]
    [InlineData("5fbae74a-af4a-4a65-a481-941aaf461bf8", "common", null, "synthetic-secret", AccountsOrigin, true)]
    [InlineData("5fbae74a-af4a-4a65-a481-941aaf461bf8", null, "https://login.microsoftonline.com/consumers", "synthetic-secret", AccountsOrigin, true)]
    public void MicrosoftProviderIsRegisteredOnlyWithValidOAuthSettings(
        string? clientId, string? tenantId, string? authority, string? secret, string? origin, bool enabled)
    {
        // Arrange
        var env = new Dictionary<string, string?>
        {
            ["GRAPH_CLIENT_ID"] = clientId,
            ["GRAPH_TENANT_ID"] = tenantId,
            ["GRAPH_AUTHORITY"] = authority,
            ["GRAPH_CLIENT_SECRET"] = secret,
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = origin
        };
        var builder = Host.CreateEmptyApplicationBuilder(null).UseSettings(env);
        builder.RegisterTestAccountProviders();

        // Act
        builder.AddConnectedAccounts();

        // Assert
        using var services = builder.Services.BuildServiceProvider();
        Assert.Equal(enabled, services.GetKeyedService<IAccountProvider>(ConnectedAccountProviders.Graph) is not null);
        Assert.Null(services.GetRequiredService<ConnectedAccountSettings>().Find(ConnectedAccountProviders.Google));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void UnconfiguredProvidersDoNotProduceDiagnostics(string? value)
    {
        // Arrange

        // Act
        var settings = TestAccountProviders.Settings(_ => value);

        // Assert
        Assert.Empty(settings.Enabled);
        Assert.Empty(settings.Diagnostics);
    }

    [Fact]
    public void InvalidSettingsDisableOnlyThatProviderWithoutLoggingValues()
    {
        // Arrange
        var env = new Dictionary<string, string?>
        {
            ["GRAPH_CLIENT_ID"] = "invalid-secret-value",
            ["GRAPH_AUTHORITY"] = "https://unexpected.example/common",
            ["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com",
            ["GOOGLE_CLIENT_SECRET"] = "synthetic-secret",
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = AccountsOrigin
        };
        // Act
        var mixed = TestAccountProviders.Settings(env.GetValueOrDefault);

        // Assert
        Assert.Equal("google", Assert.Single(mixed.Enabled).ProviderId);
        var warning = Assert.Single(mixed.Diagnostics);
        Assert.Contains("GRAPH_CLIENT_ID", warning);
        Assert.Contains("GRAPH_CLIENT_SECRET", warning);
        Assert.Contains("GRAPH_AUTHORITY", warning);
        Assert.DoesNotContain("invalid-secret-value", warning);
        Assert.DoesNotContain("unexpected.example", warning);
    }

    [Fact]
    public void AnOriginWithAPathDisablesTheConfiguredProvider()
    {
        // Arrange
        var env = new Dictionary<string, string?>
        {
            ["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com",
            ["GOOGLE_CLIENT_SECRET"] = "synthetic-secret",
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = AccountsOrigin + "/path"
        };

        // Act
        var badOrigin = TestAccountProviders.Settings(env.GetValueOrDefault);

        // Assert
        Assert.Empty(badOrigin.Enabled);
        Assert.Contains("TAYOS_CONNECTED_ACCOUNTS_ORIGIN", Assert.Single(badOrigin.Diagnostics));
    }

    [Theory]
    [InlineData(null, null, null, false)]
    [InlineData("synthetic.apps.googleusercontent.com", null, AccountsOrigin, false)]
    [InlineData("invalid-client", "synthetic-secret", AccountsOrigin, false)]
    [InlineData("synthetic.apps.googleusercontent.com", "synthetic-secret", "http://accounts.example.test", false)]
    [InlineData("synthetic.apps.googleusercontent.com", "synthetic-secret", AccountsOrigin, true)]
    public void GoogleProviderIsRegisteredOnlyWithValidOAuthSettings(string? clientId, string? secret, string? origin, bool enabled)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(null).UseSettings(new Dictionary<string, string?>
        {
            ["GOOGLE_CLIENT_ID"] = clientId,
            ["GOOGLE_CLIENT_SECRET"] = secret,
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = origin
        });
        builder.RegisterTestAccountProviders();

        // Act
        builder.AddConnectedAccounts();

        // Assert
        using var provider = builder.Services.BuildServiceProvider();
        Assert.Equal(enabled, provider.GetKeyedService<IAccountProvider>(ConnectedAccountProviders.Google) is not null);
    }

    [Theory]
    [InlineData(null, null, null, null, false)]
    [InlineData("http://login.example.test", "https://login.example.test", "client", "test-only", false)]
    [InlineData("https://login.example.test", null, "client", "test-only", false)]
    [InlineData("https://login.example.test", "http://login.example.test", "client", "test-only", false)]
    [InlineData("https://login.example.test", "https://login.example.test", "", "test-only", false)]
    [InlineData("https://login.example.test", "https://login.example.test", "client", " ", false)]
    [InlineData("https://login.example.test", "https://login.example.test", "client", "test-only", true)]
    public async Task OwnerSignInRequiresHttpsEndpointsAndCompleteClientSettings(
        string? authority, string? issuer, string? clientId, string? clientSecret, bool enabled)
    {
        // Arrange
        var configuration = new ConfigurationManager
        {
            ["TAYOS_OIDC_AUTHORITY"] = authority,
            ["TAYOS_OIDC_ISSUER"] = issuer,
            ["TAYOS_OIDC_CLIENT_ID"] = clientId,
            ["TAYOS_OIDC_CLIENT_SECRET"] = clientSecret
        };
        var registrations = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System);

        // Act
        registrations.AddSignIn(configuration);

        // Assert
        await using var services = registrations.BuildServiceProvider();
        Assert.Equal(enabled, services.GetRequiredService<OidcSignIn>().Enabled);
        var schemes = services.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.Equal(enabled, await schemes.GetSchemeAsync(OidcSignIn.OidcScheme) is not null);
        Assert.Equal(enabled ? "/auth/sign-in" : "/sign-in",
            services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(OidcSignIn.CookieScheme).LoginPath.Value);
    }
}
