using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace TayOs.Tests;

public sealed class AutheliaDevelopmentTests
{
    [Fact]
    public async Task DefaultAppHostWiresLocalOidcAndHonorsPasswordOverride()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var passwordOverride = Guid.NewGuid().ToString("N");
        var clientSecretOverride = Guid.NewGuid().ToString("N");
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.TayOs_AppHost>(
            ["--Authelia:Port=18443"], timeout.Token);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Parameters:authelia-password"] = passwordOverride,
            ["Parameters:authelia-client-secret"] = clientSecretOverride,
            ["Parameters:postgres-password"] = Guid.NewGuid().ToString("N")
        });
        await using var app = await builder.BuildAsync(timeout.Token);

        var authelia = Assert.IsType<ContainerResource>(Assert.Single(builder.Resources, r => r.Name == "authelia"));
        var web = Assert.Single(builder.Resources, r => r.Name == "os-web");
        Assert.DoesNotContain(builder.Resources, r => r.Name == "os-web-wrong-issuer");
        var autheliaWait = Assert.Single(web.Annotations.OfType<WaitAnnotation>(), wait => wait.Resource == authelia);
        Assert.Equal(WaitType.WaitUntilStarted, autheliaWait.WaitType);
        var authEndpoint = Assert.Single(authelia.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(18443, authEndpoint.Port);
        authEndpoint.AllocatedEndpoint = new AllocatedEndpoint(authEndpoint, "localhost", 18443, "9091");
        var webEndpoint = Assert.Single(web.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal("https", webEndpoint.UriScheme);
        webEndpoint.AllocatedEndpoint = new AllocatedEndpoint(webEndpoint, "localhost", 19443, "19444");
        var postgres = Assert.Single(builder.Resources, r => r.Name == "postgres");
        var dbEndpoint = Assert.Single(postgres.Annotations.OfType<EndpointAnnotation>());
        dbEndpoint.AllocatedEndpoint = new AllocatedEndpoint(dbEndpoint, "localhost", 15432, "5432");

        var password = Assert.IsType<ParameterResource>(Assert.Single(builder.Resources, r => r.Name == "authelia-password"));
        Assert.True(password.Secret);
        Assert.Equal(passwordOverride, await password.GetValueAsync(timeout.Token));

        var execution = app.Services.GetRequiredService<DistributedApplicationExecutionContext>();
        var authEnvironment = await GetEnvironmentAsync(authelia);
        var webEnvironment = await GetEnvironmentAsync(web);
        Assert.Equal("https://127.0.0.1:18443", authEnvironment["LOCAL_ISSUER"]);
        Assert.Equal("https://localhost:19443/signin-oidc", authEnvironment["LOCAL_CALLBACK"]);
        Assert.Equal(authEnvironment["LOCAL_ISSUER"], webEnvironment["TAYOS_OIDC_AUTHORITY"]);
        Assert.Equal(authEnvironment["LOCAL_ISSUER"], webEnvironment["TAYOS_OIDC_ISSUER"]);
        Assert.Equal(clientSecretOverride, webEnvironment["TAYOS_OIDC_CLIENT_SECRET"]);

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
