using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Provider.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphConfigurationTests
{
    [Fact]
    public void UsesTheConfiguredEntraTenantForOAuthAndKeepsGraphUserInfo()
    {
        // Arrange
        const string tenant = "e5d1bfcc-0174-48e5-b759-56d9a391406d";
        const string client = "ca4aef05-12ec-4a74-b1fa-6b18571f6a1a";
        using var host = MicrosoftTestServices.CreateBuilder().Build();
        var definition = Assert.Single(host.Services.GetServices<AccountProviderDefinition>(),
            provider => provider.Kind.Id == ConnectedAccountProviders.Graph);

        // Act
        var configuration = definition.ReadConfiguration(name => name switch
        {
            "GRAPH_CLIENT_ID" => client.ToUpperInvariant(),
            "GRAPH_CLIENT_SECRET" => "synthetic-secret",
            "GRAPH_AUTHORITY" => $"https://login.microsoftonline.com/{tenant.ToUpperInvariant()}/",
            _ => null
        });

        // Assert
        var registration = Assert.IsType<AccountProviderRegistration>(configuration.Registration);
        Assert.Equal(definition.Kind, registration.Kind);
        Assert.Equal(client, registration.ClientId);
        Assert.Equal("synthetic-secret", registration.ClientSecret);
        Assert.Equal($"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/authorize", registration.AuthorizationEndpoint);
        Assert.Equal($"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token", registration.TokenEndpoint);
        Assert.Equal("https://graph.microsoft.com/oidc/userinfo", registration.UserInfoEndpoint);
        Assert.Equal(["openid", "profile", "email", "offline_access"], registration.SignInScopes);
        Assert.Equal("select_account", registration.AuthorizationParameters["prompt"]);
    }
}
