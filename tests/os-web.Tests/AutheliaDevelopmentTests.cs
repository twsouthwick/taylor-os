using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
public sealed class AutheliaDevelopmentTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AppHostWiresLocalOidcAndOptionalConnectedAccountClients(bool configureClients, bool overrideUser)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var passwordOverride = Guid.NewGuid().ToString("N");
        var clientSecretOverride = Guid.NewGuid().ToString("N");
        const string accountsOrigin = "https://dashboard.example.test";
        const string microsoftClientId = "5fbae74a-af4a-4a65-a481-941aaf461bf8";
        const string googleClientId = "synthetic.apps.googleusercontent.com";
        var clientArgs = new List<string> { "--Authelia:Port=18443" };
        if (overrideUser)
        {
            clientArgs.AddRange([
                "--Authelia:Users:0:Username=alice",
                "--Authelia:Users:0:DisplayName=Alice Fixture",
                "--Authelia:Users:0:Email=alice@example.test"
            ]);
        }

        if (configureClients)
        {
            clientArgs.AddRange([
                $"--Parameters:connected-accounts-origin={accountsOrigin}",
                $"--Parameters:graph-client-id={microsoftClientId}",
                "--Parameters:graph-client-secret=synthetic-graph-secret",
                "--Parameters:graph-tenant-id=common",
                $"--Parameters:google-client-id={googleClientId}",
                "--Parameters:google-client-secret=synthetic-google-secret"]);
        }

        var builder = await TestAppHost.CreateBuilderAsync(
            clientArgs.ToArray(), timeout.Token);
        Assert.Equal("Testing", builder.Environment.EnvironmentName);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Parameters:authelia-password"] = passwordOverride,
            ["Parameters:authelia-client-secret"] = clientSecretOverride,
            ["Parameters:news-browser-key"] = Guid.NewGuid().ToString("N"),
            ["Parameters:postgres-password"] = Guid.NewGuid().ToString("N")
        });
        await using var app = await builder.BuildAsync(timeout.Token);

        var authelia = Assert.IsAssignableFrom<ContainerResource>(Assert.Single(builder.Resources, r => r.Name == "authelia"));
        var web = Assert.Single(builder.Resources, r => r.Name == "os-web");
        Assert.DoesNotContain(builder.Resources, r => r.Name == "os-web-wrong-issuer");
        var autheliaWait = Assert.Single(web.Annotations.OfType<WaitAnnotation>(), wait => wait.Resource == authelia);
        Assert.Equal(WaitType.WaitUntilStarted, autheliaWait.WaitType);
        var authEndpoint = Assert.Single(authelia.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(18443, authEndpoint.Port);
        authEndpoint.AllocatedEndpoint = new AllocatedEndpoint(authEndpoint, "localhost", 18443, "9091");
        var webEndpoint = Assert.Single(web.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal("https", webEndpoint.UriScheme);
        Assert.Equal(7097, webEndpoint.Port);
        webEndpoint.AllocatedEndpoint = new AllocatedEndpoint(webEndpoint, "localhost", 7097, "19444");
        var postgres = Assert.Single(builder.Resources, r => r.Name == "postgres");
        var dbEndpoint = Assert.Single(postgres.Annotations.OfType<EndpointAnnotation>());
        dbEndpoint.AllocatedEndpoint = new AllocatedEndpoint(dbEndpoint, "localhost", 15432, "5432");
        // The publisher sign-in browser runs as its own process with no database or cache reference.
        var newsBrowser = Assert.Single(builder.Resources, r => r.Name == "news-browser");
        var browserEndpoint = Assert.Single(newsBrowser.Annotations.OfType<EndpointAnnotation>(), endpoint => endpoint.Name == "http");
        browserEndpoint.AllocatedEndpoint = new AllocatedEndpoint(browserEndpoint, "localhost", 15098, "5098");

        var password = Assert.IsType<ParameterResource>(Assert.Single(builder.Resources, r => r.Name == "authelia-password"));
        Assert.True(password.Secret);
        Assert.Equal(passwordOverride, await password.GetValueAsync(timeout.Token));

        var configFiles = Assert.Single(authelia.Annotations.OfType<ContainerFileSystemCallbackAnnotation>(),
            annotation => annotation.DestinationPath == "/config");
        var files = await configFiles.Callback(new() { Services = app.Services, Model = authelia }, timeout.Token);
        var usersFile = Assert.Single(files.OfType<ContainerFile>(), file => file.Name == "users.yml");
        using var userDatabase = JsonDocument.Parse(Assert.IsType<string>(usersFile.Contents));
        var user = Assert.Single(userDatabase.RootElement.GetProperty("users").EnumerateObject());
        Assert.Equal(overrideUser ? "alice" : "developer", user.Name);
        Assert.Equal(overrideUser ? "alice@example.test" : "developer@example.test", user.Value.GetProperty("email").GetString());

        var execution = app.Services.GetRequiredService<DistributedApplicationExecutionContext>();
        var authEnvironment = await GetEnvironmentAsync(authelia);
        var webEnvironment = await GetEnvironmentAsync(web);
        Assert.Equal("https://127.0.0.1:18443", authEnvironment["LOCAL_ISSUER"]);
        Assert.Equal("https://localhost:7097/signin-oidc", authEnvironment["LOCAL_CALLBACK"]);
        Assert.Equal(authEnvironment["LOCAL_ISSUER"], webEnvironment["TAYOS_OIDC_AUTHORITY"]);
        Assert.Equal(authEnvironment["LOCAL_ISSUER"], webEnvironment["TAYOS_OIDC_ISSUER"]);
        Assert.Equal(clientSecretOverride, webEnvironment["TAYOS_OIDC_CLIENT_SECRET"]);
        var browserEnvironment = await GetEnvironmentAsync(newsBrowser);
        Assert.Equal("http://news-browser", webEnvironment["NewsBrowser__Url"]);
        Assert.Equal(new Uri("http://localhost:15098"), new Uri(webEnvironment["services__news-browser__http__0"]));
        Assert.True(browserEnvironment["NewsBrowser__Key"].Length >= 32);
        Assert.Equal(browserEnvironment["NewsBrowser__Key"], webEnvironment["NewsBrowser__Key"]);
        Assert.DoesNotContain(browserEnvironment.Keys, name => name.StartsWith("ConnectionStrings__", StringComparison.Ordinal));
        Assert.Equal(configureClients ? accountsOrigin : "https://localhost:7097",
            webEnvironment["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"]);

        if (configureClients)
        {
            var settings = TestAccountProviders.Settings(webEnvironment.GetValueOrDefault);
            Assert.Empty(settings.Diagnostics);
            var microsoft = Assert.Single(settings.Enabled, r => r.ProviderId == ConnectedAccountSettings.Graph);
            var google = Assert.Single(settings.Enabled, r => r.ProviderId == ConnectedAccountSettings.Google);
            Assert.Equal(microsoftClientId, microsoft.Provider.ClientId);
            Assert.Equal(googleClientId, google.Provider.ClientId);
            Assert.Equal(accountsOrigin + "/auth/accounts/graph/callback", microsoft.CallbackUrl);
            Assert.Equal(accountsOrigin + "/auth/accounts/google/callback", google.CallbackUrl);
            Assert.Equal("https://login.microsoftonline.com/common/oauth2/v2.0/token", microsoft.Provider.TokenEndpoint);
            Assert.Equal("synthetic-graph-secret", microsoft.Provider.ClientSecret);
            Assert.Equal("synthetic-google-secret", google.Provider.ClientSecret);
            foreach (var name in new[] { "graph-client-secret", "google-client-secret" })
            {
                var parameter = Assert.Single(builder.Resources.OfType<ParameterResource>(), r => r.Name == name);
                Assert.True(parameter.Secret);
            }
        }

        async Task<Dictionary<string, string>> GetEnvironmentAsync(IResource resource)
        {
            var result = await ExecutionConfigurationBuilder.Create(resource)
                .WithEnvironmentVariablesConfig()
                .BuildAsync(execution, cancellationToken: timeout.Token);
            Assert.Null(result.Exception);
            return result.EnvironmentVariables.ToDictionary();
        }
    }
}
