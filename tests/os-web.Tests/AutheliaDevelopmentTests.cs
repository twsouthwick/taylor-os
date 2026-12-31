using System.Collections.Concurrent;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Integration")]
public sealed class AutheliaDevelopmentTests(AutheliaDevelopmentTests.AppHosts hosts) : IClassFixture<AutheliaDevelopmentTests.AppHosts>
{
    private const string AccountsOrigin = "https://dashboard.example.test";
    private const string MicrosoftClientId = "5fbae74a-af4a-4a65-a481-941aaf461bf8";
    private const string GoogleClientId = "synthetic.apps.googleusercontent.com";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TheDashboardWaitsForAutheliaOnTheFixedLocalPorts(bool configureClients, bool overrideUser)
    {
        // Arrange
        var host = await hosts.GetAsync(configureClients, overrideUser);

        // Act
        var authelia = Assert.Single(host.Builder.Resources, r => r.Name == "authelia");
        var web = Assert.Single(host.Builder.Resources, r => r.Name == "os-web");

        // Assert
        Assert.Equal("Testing", host.Builder.Environment.EnvironmentName);
        Assert.IsAssignableFrom<ContainerResource>(authelia);
        Assert.DoesNotContain(host.Builder.Resources, r => r.Name == "os-web-wrong-issuer");
        Assert.DoesNotContain(host.Builder.Resources, r => r.Name == "news-browser");
        var autheliaWait = Assert.Single(web.Annotations.OfType<WaitAnnotation>(), wait => wait.Resource == authelia);
        Assert.Equal(WaitType.WaitUntilStarted, autheliaWait.WaitType);
        Assert.Equal(18443, Assert.Single(authelia.Annotations.OfType<EndpointAnnotation>()).Port);
        var webEndpoint = Assert.Single(web.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal("https", webEndpoint.UriScheme);
        Assert.Equal(7097, webEndpoint.Port);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task TheAutheliaPasswordIsASecretParameterThatConfigurationOverrides(bool configureClients, bool overrideUser)
    {
        // Arrange
        var host = await hosts.GetAsync(configureClients, overrideUser);
        var password = Assert.IsType<ParameterResource>(Assert.Single(host.Builder.Resources, r => r.Name == "authelia-password"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var value = await password.GetValueAsync(timeout.Token);

        // Assert
        Assert.True(password.Secret);
        Assert.Equal(host.PasswordOverride, value);
    }

    [Theory]
    [InlineData(false, false, "developer", "developer@example.test")]
    [InlineData(true, false, "developer", "developer@example.test")]
    [InlineData(false, true, "alice", "alice@example.test")]
    public async Task AutheliaSeedsOnlyTheConfiguredUser(bool configureClients, bool overrideUser, string username, string email)
    {
        // Arrange
        var host = await hosts.GetAsync(configureClients, overrideUser);
        var configFiles = Assert.Single(host.Authelia.Annotations.OfType<ContainerFileSystemCallbackAnnotation>(),
            annotation => annotation.DestinationPath == "/config");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var files = await configFiles.Callback(new() { Services = host.App.Services, Model = host.Authelia }, timeout.Token);

        // Assert
        var usersFile = Assert.Single(files.OfType<ContainerFile>(), file => file.Name == "users.yml");
        using var userDatabase = JsonDocument.Parse(Assert.IsType<string>(usersFile.Contents));
        var user = Assert.Single(userDatabase.RootElement.GetProperty("users").EnumerateObject());
        Assert.Equal(username, user.Name);
        Assert.Equal(email, user.Value.GetProperty("email").GetString());
    }

    [Theory]
    [InlineData(false, false, "https://localhost:7097")]
    [InlineData(true, false, AccountsOrigin)]
    [InlineData(false, true, "https://localhost:7097")]
    public async Task TheDashboardTrustsTheLocalIssuerAndItsCallback(bool configureClients, bool overrideUser, string accountsOrigin)
    {
        // Arrange
        var host = await hosts.GetAsync(configureClients, overrideUser);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var authEnvironment = await host.GetEnvironmentAsync(host.Authelia, timeout.Token);
        var webEnvironment = await host.GetEnvironmentAsync(host.Web, timeout.Token);

        // Assert
        Assert.Equal("https://127.0.0.1:18443", authEnvironment["LOCAL_ISSUER"]);
        Assert.Equal("https://localhost:7097/signin-oidc", authEnvironment["LOCAL_CALLBACK"]);
        Assert.Equal(authEnvironment["LOCAL_ISSUER"], webEnvironment["TAYOS_OIDC_AUTHORITY"]);
        Assert.Equal(authEnvironment["LOCAL_ISSUER"], webEnvironment["TAYOS_OIDC_ISSUER"]);
        Assert.Equal(host.ClientSecretOverride, webEnvironment["TAYOS_OIDC_CLIENT_SECRET"]);
        Assert.DoesNotContain(webEnvironment.Keys, name => name.StartsWith("NewsBrowser__", StringComparison.Ordinal));
        Assert.Equal(accountsOrigin, webEnvironment["TAYOS_CONNECTED_ACCOUNTS_ORIGIN"]);
    }

    [Fact]
    public async Task ConfiguredConnectedAccountClientsAreEnabledWithTheirCallbacksAndSecretParameters()
    {
        // Arrange
        var host = await hosts.GetAsync(configureClients: true, overrideUser: false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Act
        var settings = TestAccountProviders.Settings((await host.GetEnvironmentAsync(host.Web, timeout.Token)).GetValueOrDefault);

        // Assert
        Assert.Empty(settings.Diagnostics);
        var microsoft = Assert.Single(settings.Enabled, r => r.ProviderId == ConnectedAccountProviders.Graph);
        var google = Assert.Single(settings.Enabled, r => r.ProviderId == ConnectedAccountProviders.Google);
        Assert.Equal(MicrosoftClientId, microsoft.Provider.ClientId);
        Assert.Equal(GoogleClientId, google.Provider.ClientId);
        Assert.Equal(AccountsOrigin + "/auth/accounts/graph/callback", microsoft.CallbackUrl);
        Assert.Equal(AccountsOrigin + "/auth/accounts/google/callback", google.CallbackUrl);
        Assert.Equal("https://login.microsoftonline.com/common/oauth2/v2.0/token", microsoft.Provider.TokenEndpoint);
        Assert.Equal("synthetic-graph-secret", microsoft.Provider.ClientSecret);
        Assert.Equal("synthetic-google-secret", google.Provider.ClientSecret);
        foreach (var name in new[] { "graph-client-secret", "google-client-secret" })
        {
            var parameter = Assert.Single(host.Builder.Resources.OfType<ParameterResource>(), r => r.Name == name);
            Assert.True(parameter.Secret);
        }
    }

    /// <summary>
    /// Builds the AppHost once per configuration for the class, without starting it, and allocates the endpoints that
    /// environment callbacks read.
    /// </summary>
    public sealed class AppHosts : IAsyncLifetime
    {
        private readonly ConcurrentDictionary<(bool, bool), Lazy<Task<BuiltAppHost>>> _hosts = new();

        internal Task<BuiltAppHost> GetAsync(bool configureClients, bool overrideUser) => _hosts.GetOrAdd((configureClients, overrideUser),
            key => new(() => BuildAsync(key.Item1, key.Item2))).Value;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            foreach (var host in _hosts.Values.Where(host => host.IsValueCreated))
            {
                if (host.Value.IsCompletedSuccessfully)
                    await host.Value.Result.App.DisposeAsync();
            }
        }

        private static async Task<BuiltAppHost> BuildAsync(bool configureClients, bool overrideUser)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var passwordOverride = Guid.NewGuid().ToString("N");
            var clientSecretOverride = Guid.NewGuid().ToString("N");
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
                    $"--Parameters:connected-accounts-origin={AccountsOrigin}",
                    $"--Parameters:graph-client-id={MicrosoftClientId}",
                    "--Parameters:graph-client-secret=synthetic-graph-secret",
                    "--Parameters:graph-tenant-id=common",
                    $"--Parameters:google-client-id={GoogleClientId}",
                    "--Parameters:google-client-secret=synthetic-google-secret"]);
            }

            var builder = await TestAppHost.CreateBuilderAsync(clientArgs.ToArray(), timeout.Token);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Parameters:authelia-password"] = passwordOverride,
                ["Parameters:authelia-client-secret"] = clientSecretOverride,
                ["Parameters:postgres-password"] = Guid.NewGuid().ToString("N")
            });
            var app = await builder.BuildAsync(timeout.Token);
            var authelia = builder.Resources.Single(r => r.Name == "authelia");
            var web = builder.Resources.Single(r => r.Name == "os-web");
            Allocate(authelia, 18443, "9091");
            Allocate(web, 7097, "19444");
            Allocate(builder.Resources.Single(r => r.Name == "postgres"), 15432, "5432");
            return new(builder, app, authelia, web, passwordOverride, clientSecretOverride);

            static void Allocate(IResource resource, int port, string targetPort)
            {
                var endpoint = resource.Annotations.OfType<EndpointAnnotation>().Single();
                endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", port, targetPort);
            }
        }
    }

    internal sealed record BuiltAppHost(IDistributedApplicationTestingBuilder Builder, DistributedApplication App, IResource Authelia,
        IResource Web, string PasswordOverride, string ClientSecretOverride)
    {
        public async Task<Dictionary<string, string>> GetEnvironmentAsync(IResource resource, CancellationToken cancellation)
        {
            var result = await ExecutionConfigurationBuilder.Create(resource)
                .WithEnvironmentVariablesConfig()
                .BuildAsync(App.Services.GetRequiredService<DistributedApplicationExecutionContext>(), cancellationToken: cancellation);
            Assert.Null(result.Exception);
            return result.EnvironmentVariables.ToDictionary();
        }
    }
}
