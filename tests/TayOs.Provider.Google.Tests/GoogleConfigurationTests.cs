using Microsoft.Extensions.DependencyInjection;
using TayOs.Plugins;
using TayOs.Services;
using Xunit;

namespace TayOs.Provider.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GoogleConfigurationTests
{
    [Fact]
    public void GoogleSuppliesOfflineConsentAndOpenIdEndpointsToTheHost()
    {
        // Arrange
        var builder = GoogleTestServices.CreateBuilder();
        using var host = builder.Build();
        var services = host.Services;
        var definition = Assert.Single(services.GetServices<AccountProviderDefinition>(),
            provider => provider.Kind.Id == ConnectedAccountProviders.Google);

        // Act
        var configuration = definition.ReadConfiguration(key => builder.Configuration[key]);

        // Assert
        var registration = Assert.IsType<AccountProviderRegistration>(configuration.Registration);
        Assert.Equal(definition.Kind, registration.Kind);
        Assert.Equal("https://accounts.google.com/o/oauth2/v2/auth", registration.AuthorizationEndpoint);
        Assert.Equal("https://oauth2.googleapis.com/token", registration.TokenEndpoint);
        Assert.Equal("https://openidconnect.googleapis.com/v1/userinfo", registration.UserInfoEndpoint);
        Assert.Equal(["openid", "profile", "email"], registration.SignInScopes);
        Assert.Equal("offline", registration.AuthorizationParameters["access_type"]);
        Assert.Equal("consent select_account", registration.AuthorizationParameters["prompt"]);
    }
}
