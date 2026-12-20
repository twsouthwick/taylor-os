using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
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
        var env = new Dictionary<string, string?>
        {
            ["GRAPH_CLIENT_ID"] = clientId,
            ["GRAPH_TENANT_ID"] = tenantId,
            ["GRAPH_AUTHORITY"] = authority,
            ["GRAPH_CLIENT_SECRET"] = secret,
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = origin
        };
        var options = new ConnectedAccountSettings(env.GetValueOrDefault);
        Assert.Equal(enabled, options.Find(ConnectedAccountSettings.Graph) is not null);
        Assert.Null(options.Find(ConnectedAccountSettings.Google));
        using var services = new ServiceCollection().AddSingleton(TimeProvider.System)
            .AddTayOsMicrosoft(options).BuildServiceProvider();

        Assert.Equal(enabled, services.GetKeyedService<IAccountProvider>(ConnectedAccountProviders.Graph) is not null);
    }

    [Fact]
    public void InvalidSettingsDisableOnlyThatProviderWithoutLoggingValues()
    {
        Assert.Empty(new ConnectedAccountSettings(_ => null).Diagnostics);
        // Blank values, as an optional Compose pass-through sets them, leave both providers unconfigured without warnings.
        var blank = new ConnectedAccountSettings(_ => "");
        Assert.Empty(blank.Enabled);
        Assert.Empty(blank.Diagnostics);
        var env = new Dictionary<string, string?>
        {
            ["GRAPH_CLIENT_ID"] = "invalid-secret-value",
            ["GRAPH_AUTHORITY"] = "https://unexpected.example/common",
            ["GOOGLE_CLIENT_ID"] = "synthetic.apps.googleusercontent.com",
            ["GOOGLE_CLIENT_SECRET"] = "synthetic-secret",
            ["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = AccountsOrigin
        };
        var mixed = new ConnectedAccountSettings(env.GetValueOrDefault);

        Assert.Equal("google", Assert.Single(mixed.Enabled).ProviderId);
        var warning = Assert.Single(mixed.Diagnostics);
        Assert.Contains("GRAPH_CLIENT_ID", warning);
        Assert.Contains("GRAPH_CLIENT_SECRET", warning);
        Assert.Contains("GRAPH_AUTHORITY", warning);
        Assert.DoesNotContain("invalid-secret-value", warning);
        Assert.DoesNotContain("unexpected.example", warning);

        env.Remove("GRAPH_CLIENT_ID");
        env.Remove("GRAPH_AUTHORITY");
        env["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"] = AccountsOrigin + "/path";
        var badOrigin = new ConnectedAccountSettings(env.GetValueOrDefault);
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
        var settings = new ConnectedAccountSettings(key => key switch
        {
            "GOOGLE_CLIENT_ID" => clientId,
            "GOOGLE_CLIENT_SECRET" => secret,
            "TAYOS_CONNECTED_ACCOUNTS_ORIGIN" => origin,
            _ => null
        });
        var services = new ServiceCollection();
        services.AddTayOsGoogle(settings);
        using var provider = services.BuildServiceProvider();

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
    public void OidcRequiresHttpsEndpointsAndCompleteClientSettings(
        string? authority, string? issuer, string? clientId, string? clientSecret, bool enabled)
    {
        Assert.Equal(enabled, new OidcSignIn(authority, issuer, clientId, clientSecret).Enabled);
    }
}
