using Microsoft.Extensions.Configuration;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class OptionsGatingTests
{
    [Theory]
    [InlineData("", "", false)]
    [InlineData("synthetic-client", "", false)]
    [InlineData(" ", "synthetic-tenant", false)]
    [InlineData("synthetic-client", "synthetic-tenant", true)]
    public void GraphRequiresBothClientAndTenant(string clientId, string tenantId, bool enabled)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Graph:ClientId"] = clientId,
                ["Graph:TenantId"] = tenantId
            }).Build();

        Assert.Equal(enabled, new MailboxAuthService(configuration).IsGraphConfigured());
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
