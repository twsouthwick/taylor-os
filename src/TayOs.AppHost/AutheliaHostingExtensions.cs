using System.Security.Cryptography;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.Configuration;

namespace TayOs.AppHost;

internal static class AutheliaHostingExtensions
{
    private const string Https = "https";

    public static IResourceBuilder<ContainerResource> AddAutheliaDevelopmentSignIn(
        this IDistributedApplicationBuilder builder,
        IResourceBuilder<DotnetProjectResource> web)
    {
        var password = builder.AddParameter("authelia-password", new GenerateParameterDefault { MinLength = 32 },
            secret: true, persist: true);
        var clientSecret = builder.AddParameter("authelia-client-secret", new GenerateParameterDefault { MinLength = 32 },
            secret: true, persist: true);
        var authelia = AddAuthelia(builder, builder.Configuration.GetValue<int?>("Authelia:Port"))
            .WithContainerFiles("/config", async (_, cancellationToken) => CreateDevelopmentFiles(
                await password.Resource.GetValueAsync(cancellationToken),
                await clientSecret.Resource.GetValueAsync(cancellationToken)))
            .WithHttpHealthCheck("/api/health", endpointName: Https);

        // Use Aspire's development certificate export instead of writing a second certificate to disk.
#pragma warning disable ASPIRECERTIFICATES001
        authelia.WithHttpsCertificateConfiguration(context =>
        {
            context.EnvironmentVariables["AUTHELIA_SERVER_TLS_CERTIFICATE"] = context.CertificatePath;
            context.EnvironmentVariables["AUTHELIA_SERVER_TLS_KEY"] = context.KeyPath;
            return Task.CompletedTask;
        });
#pragma warning restore ASPIRECERTIFICATES001

        var issuer = GetLoopbackIssuer(authelia);
        web.WithHttpsEndpoint()
            .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
            .WithDeveloperCertificateTrust(true)
            .WithEnvironment("TAYOS_OIDC_AUTHORITY", issuer)
            .WithEnvironment("TAYOS_OIDC_ISSUER", issuer)
            .WithEnvironment("TAYOS_OIDC_CLIENT_ID", "taylor-os-local")
            .WithEnvironment("TAYOS_OIDC_CLIENT_SECRET", clientSecret)
            // The HTTPS probe requires host certificate trust, which may not be configured yet.
            .WaitForStart(authelia);

        return authelia.WithEnvironment(async context =>
        {
            context.EnvironmentVariables["LOCAL_ISSUER"] = await ResolveIssuerAsync(issuer, context.CancellationToken);
            context.EnvironmentVariables["LOCAL_CALLBACK"] = await GetCallbackAsync(web, context.CancellationToken);
        });
    }

    public static IResourceBuilder<ContainerResource> AddAutheliaTestSignIn(
        this IDistributedApplicationBuilder builder,
        string fixtureDirectory,
        IResourceBuilder<DotnetProjectResource> web,
        IResourceBuilder<DotnetProjectResource> wrongIssuerWeb)
    {
        const string clientId = "taylor-os-test";
        var secret = builder.AddParameter("test-oidc-client-secret", secret: true);
        var authelia = AddAuthelia(builder).WithBindMount(fixtureDirectory, "/config", isReadOnly: true);
        var issuer = GetLoopbackIssuer(authelia);
        ConfigureClient(web).WithEnvironment("TAYOS_OIDC_ISSUER", issuer);
        ConfigureClient(wrongIssuerWeb).WithEnvironment("TAYOS_OIDC_ISSUER", $"{issuer}/different-tenant");

        // These are addresses for the browser to visit, not container-to-web network dependencies.
        return authelia.WithEnvironment(async context =>
        {
            context.EnvironmentVariables["FIXTURE_ISSUER"] = await ResolveIssuerAsync(issuer, context.CancellationToken);
            context.EnvironmentVariables["FIXTURE_CALLBACK"] = await GetCallbackAsync(web, context.CancellationToken);
            context.EnvironmentVariables["FIXTURE_WRONG_ISSUER_CALLBACK"] = await GetCallbackAsync(wrongIssuerWeb, context.CancellationToken);
        });

        IResourceBuilder<DotnetProjectResource> ConfigureClient(IResourceBuilder<DotnetProjectResource> resource) =>
            resource.WithHttpsEndpoint()
                .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
                .WithEnvironment("Kestrel__Certificates__Default__Path", Path.Combine(fixtureDirectory, "server.pfx"))
                .WithEnvironment("SSL_CERT_FILE", Path.Combine(fixtureDirectory, "root.pem"))
                .WithEnvironment("TAYOS_OIDC_AUTHORITY", issuer)
                .WithEnvironment("TAYOS_OIDC_CLIENT_ID", clientId)
                .WithEnvironment("TAYOS_OIDC_CLIENT_SECRET", secret)
                .WithReference(authelia.GetEndpoint(Https))
                .WaitForStart(authelia);
    }

    private static IResourceBuilder<ContainerResource> AddAuthelia(IDistributedApplicationBuilder builder, int? port = null) =>
        builder.AddContainer("authelia", "authelia/authelia", "4.39.15")
            .WithHttpsEndpoint(port: port, targetPort: 9091)
            .WithEnvironment("X_AUTHELIA_CONFIG_FILTERS", "template");

    // An IP-based cookie domain keeps Authelia's cookies separate from the web app's localhost cookies.
    private static ReferenceExpression GetLoopbackIssuer(IResourceBuilder<ContainerResource> authelia) =>
        ReferenceExpression.Create($"https://127.0.0.1:{authelia.GetEndpoint(Https, KnownNetworkIdentifiers.LocalhostNetwork).Property(EndpointProperty.Port)}");

    private static async Task<string> ResolveIssuerAsync(ReferenceExpression issuer, CancellationToken cancellationToken) =>
        await issuer.GetValueAsync(cancellationToken)
            ?? throw new InvalidOperationException("The Authelia issuer could not be resolved.");

    // This is a browser address, not a container-to-web network dependency.
    private static async Task<string> GetCallbackAsync(IResourceBuilder<DotnetProjectResource> web, CancellationToken cancellationToken)
    {
        var endpoint = web.GetEndpoint(Https, KnownNetworkIdentifiers.LocalhostNetwork);
        var address = await endpoint.GetValueAsync(cancellationToken)
            ?? throw new InvalidOperationException($"The HTTPS endpoint for '{web.Resource.Name}' could not be resolved.");
        return $"{address}/signin-oidc";
    }

    private static ContainerFile[] CreateDevelopmentFiles(string? password, string? clientSecret)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException("The Authelia password must not be empty.");
        }
        if (string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new InvalidOperationException("The Authelia OIDC client secret must not be empty.");
        }

        using var signingKey = RSA.Create(2048);
        return
        [
            new() { Name = "configuration.yml", SourcePath = Path.Combine(AppContext.BaseDirectory, "Authelia", "development.yml") },
            TextFile("users.yml", $"""
                users:
                  developer:
                    displayname: 'Taylor OS Developer'
                    password: '{PasswordDigest(password)}'
                    email: 'developer@example.test'
                """),
            TextFile("client-digest", PasswordDigest(clientSecret)),
            TextFile("signing-key.pem", signingKey.ExportPkcs8PrivateKeyPem()),
            TextFile("session-secret", NewSecret()),
            TextFile("storage-key", NewSecret()),
            TextFile("oidc-hmac-secret", NewSecret())
        ];
    }

    private static ContainerFile TextFile(string name, string contents) =>
        new() { Name = name, Contents = contents, Mode = UnixFileMode.UserRead };

    private static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static string PasswordDigest(string password)
    {
        static string Encode(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '.');
        const int rounds = 310_000;
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, rounds, HashAlgorithmName.SHA512, 64);
        return $"$pbkdf2-sha512${rounds}${Encode(salt)}${Encode(hash)}";
    }
}
