using System.Security.Cryptography;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.Configuration;

namespace TayOs.AppHost;

internal static class AutheliaHostingExtensions
{
    private const string Https = "https";
    private const string ClientId = "taylor-os-local";
    private const int DefaultWebHttpsPort = 7097;
    private static readonly DevelopmentUser DefaultUser = new("developer", "Taylor OS Developer", "developer@example.test");

    /// <param name="wrongIssuerWeb">
    /// A second web client for the sign-in test that expects a different issuer. Its presence marks a disposable
    /// test run, so the generated secrets are not persisted.
    /// </param>
    public static IResourceBuilder<ContainerResource> AddAutheliaSignIn(
        this IDistributedApplicationBuilder builder,
        IResourceBuilder<DotnetProjectResource> web,
        IResourceBuilder<DotnetProjectResource>? wrongIssuerWeb)
    {
        var persist = wrongIssuerWeb is null;
        var password = builder.AddParameter("authelia-password", new GenerateParameterDefault { MinLength = 32 },
            secret: true, persist: persist);
        var clientSecret = builder.AddParameter("authelia-client-secret", new GenerateParameterDefault { MinLength = 32 },
            secret: true, persist: persist);
        var users = builder.Configuration.GetSection("Authelia:Users").Get<DevelopmentUser[]>() ?? [DefaultUser];
        var authelia = AddAuthelia(builder, builder.Configuration.GetValue<int?>("Authelia:Port"))
            .WithContainerFiles("/config", async (_, cancellationToken) => CreateConfigurationFiles(
                await password.Resource.GetValueAsync(cancellationToken),
                await clientSecret.Resource.GetValueAsync(cancellationToken),
                users))
            .WithHttpHealthCheck("/api/health", endpointName: Https);
#pragma warning disable ASPIRECERTIFICATES001
        authelia.WithHttpsCertificateConfiguration(context =>
        {
            context.EnvironmentVariables["AUTHELIA_SERVER_TLS_CERTIFICATE"] = context.CertificatePath;
            context.EnvironmentVariables["AUTHELIA_SERVER_TLS_KEY"] = context.KeyPath;
            return Task.CompletedTask;
        });
#pragma warning restore ASPIRECERTIFICATES001

        var issuer = GetLoopbackIssuer(authelia);
        // A fixed local port keeps connected-account OAuth redirect URIs stable across runs. The disposable sign-in
        // test run uses dynamic ports so it doesn't collide with a running local instance.
        int? webPort = persist ? builder.Configuration.GetValue<int?>("Web:HttpsPort") ?? DefaultWebHttpsPort : null;
        ConfigureClient(web, webPort).WithEnvironment("TAYOS_OIDC_ISSUER", issuer);
        if (wrongIssuerWeb is not null)
        {
            ConfigureClient(wrongIssuerWeb, port: null).WithEnvironment("TAYOS_OIDC_ISSUER", $"{issuer}/different-tenant");
        }

        // These are addresses for the browser to visit, not container-to-web network dependencies.
        return authelia.WithEnvironment(async context =>
        {
            context.EnvironmentVariables["LOCAL_ISSUER"] = await ResolveIssuerAsync(issuer, context.CancellationToken);
            context.EnvironmentVariables["LOCAL_CALLBACK"] = await GetCallbackAsync(web, context.CancellationToken);
            if (wrongIssuerWeb is not null)
            {
                context.EnvironmentVariables["LOCAL_WRONG_ISSUER_CALLBACK"] = await GetCallbackAsync(wrongIssuerWeb, context.CancellationToken);
            }
        });

        IResourceBuilder<DotnetProjectResource> ConfigureClient(IResourceBuilder<DotnetProjectResource> resource, int? port) =>
            resource.WithHttpsEndpoint(port: port)
                .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
                .WithEnvironment("TAYOS_OIDC_AUTHORITY", issuer)
                .WithEnvironment("TAYOS_OIDC_CLIENT_ID", ClientId)
                .WithEnvironment("TAYOS_OIDC_CLIENT_SECRET", clientSecret)
                // The HTTPS probe requires host certificate trust, which may not be configured yet.
                .WaitForStart(authelia)
                .WithDeveloperCertificateTrust(true);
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

    private static List<ContainerFile> CreateConfigurationFiles(string? password, string? clientSecret, DevelopmentUser[] users)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException("The Authelia password must not be empty.");
        }
        if (string.IsNullOrWhiteSpace(clientSecret))
        {
            throw new InvalidOperationException("The Authelia OIDC client secret must not be empty.");
        }

        var usersFile = JsonSerializer.Serialize(new
        {
            users = users.ToDictionary(user => user.Username, user => new
            {
                displayname = user.DisplayName,
                password = PasswordDigest(password),
                email = user.Email
            })
        });
        using var signingKey = RSA.Create(2048);
        return
        [
            new() { Name = "configuration.yml", SourcePath = Path.Combine(AppContext.BaseDirectory, "Authelia", "development.yml") },
            TextFile("users.yml", usersFile),
            TextFile("client-digest", PasswordDigest(clientSecret)),
            TextFile("session-secret", NewSecret()),
            TextFile("storage-key", NewSecret()),
            TextFile("oidc-hmac-secret", NewSecret()),
            TextFile("signing-key.pem", signingKey.ExportPkcs8PrivateKeyPem())
        ];
    }

    private sealed record DevelopmentUser(string Username, string DisplayName, string Email);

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
