using Xunit;

namespace TayOs.Google.Tests;

[Trait("Category", "Unit")]
public sealed class GoogleConfigurationTests
{
    [Fact]
    public void GoogleSuppliesOfflineConsentAndOpenIdEndpointsToTheHost()
    {
        var configuration = GoogleAccountProvider.ReadConfiguration(key => key switch
        {
            "GOOGLE_CLIENT_ID" => "synthetic.apps.googleusercontent.com",
            "GOOGLE_CLIENT_SECRET" => "synthetic-secret",
            _ => null
        });

        var registration = Assert.IsType<AccountProviderRegistration>(configuration.Registration);
        Assert.Equal("https://accounts.google.com/o/oauth2/v2/auth", registration.AuthorizationEndpoint);
        Assert.Equal("https://oauth2.googleapis.com/token", registration.TokenEndpoint);
        Assert.Equal("https://openidconnect.googleapis.com/v1/userinfo", registration.UserInfoEndpoint);
        Assert.Equal(["openid", "profile", "email"], registration.SignInScopes);
        Assert.Equal("offline", registration.AuthorizationParameters["access_type"]);
        Assert.Equal("consent select_account", registration.AuthorizationParameters["prompt"]);
    }
}
