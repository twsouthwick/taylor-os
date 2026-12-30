using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using TayOs.AppHost;

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithImage("pgvector/pgvector", "pg18");
var db = postgres.AddDatabase("taylordb");

var cache = builder.AddRedis("cache");

var isRunMode = builder.ExecutionContext.IsRunMode;
var isSignInTest = isRunMode && builder.Configuration.GetValue<bool>("TaylorOsTestOidc:Enabled");
const string webProjectPath = "../os-web/os-web.csproj";
var web = builder.AddDotnetProject("os-web", webProjectPath, options => options.ExcludeLaunchProfile = isRunMode && !isSignInTest)
    .WithReference(db)
    .WaitFor(db)
    .WithReference(cache);

if (isRunMode)
{
    var authelia = builder.AddAuthelia(persistSecrets: !isSignInTest);
    // Keep local OAuth redirects stable; the disposable sign-in test uses dynamic ports.
    int? webPort = isSignInTest ? null : builder.Configuration.GetValue<int?>("Web:HttpsPort") ?? 7097;
    web.WithHttpsEndpoint(port: webPort)
        .WithHttpHealthCheck("/health", endpointName: "https")
        .WithReference(authelia);

    EndpointReference? wrongIssuerCallback = null;
    if (isSignInTest)
    {
        var wrongIssuerWeb = builder.AddDotnetProject("os-web-wrong-issuer", webProjectPath, options => options.ExcludeLaunchProfile = true)
            .WithReference(db)
            .WaitFor(db)
            .WithReference(cache)
            .WithHttpsEndpoint()
            .WithHttpHealthCheck("/health", endpointName: "https")
            .WithReference(authelia, expectWrongIssuer: true);

        wrongIssuerCallback = wrongIssuerWeb.GetEndpoint("https", KnownNetworkIdentifiers.LocalhostNetwork);
    }

    authelia.WithDashboardCallbacks(web.GetEndpoint("https", KnownNetworkIdentifiers.LocalhostNetwork), wrongIssuerCallback);
}

if (!isSignInTest)
{
    if (builder.Configuration.GetValue<bool>("Weather:AllowNonCommercialOpenMeteo"))
    {
        var geocoding = builder.AddExternalService("weather-geocoding",
            builder.Configuration["Weather:GeocodingUrl"] ?? "https://geocoding-api.open-meteo.com/");
        var forecast = builder.AddExternalService("weather-forecast",
            builder.Configuration["Weather:ForecastUrl"] ?? "https://api.open-meteo.com/");
        var radar = builder.AddExternalService("weather-radar",
            builder.Configuration["Weather:RadarUrl"] ?? "https://mapservices.weather.noaa.gov/");
        var alerts = builder.AddExternalService("weather-alerts",
            builder.Configuration["Weather:AlertsUrl"] ?? "https://api.weather.gov/");
        web.WithEnvironment("Weather__AllowNonCommercialOpenMeteo", "true")
            .WithEnvironment("Weather__GeocodingUrl", geocoding)
            .WithEnvironment("Weather__ForecastUrl", forecast)
            .WithEnvironment("Weather__RadarUrl", radar)
            .WithEnvironment("Weather__AlertsUrl", alerts);
    }

    var graph = builder.AddMicrosoftClient("graph");
    var google = builder.AddGoogleClient("google");
    var github = builder.AddGitHubClient("github");
    web.WithReference(graph)
        .WithReference(google)
        .WithReference(github)
        .WithConnectedAccountOrigin(isRunMode ? web.GetEndpoint("https", KnownNetworkIdentifiers.LocalhostNetwork) : null);

    // Local schema viewer only; the Testing environment used by Aspire tests skips it.
    if (isRunMode && !builder.Environment.IsEnvironment("Testing"))
    {
        // PgWeb's lock-session setting overrides the integration's multi-session default.
        postgres.WithPgWeb(pgweb => pgweb
            .WaitFor(db)
            .WithEnvironment("PGWEB_LOCK_SESSION", "1")
            .WithArgs($"--bookmark={db.Resource.Name}", "--readonly"));
    }

    foreach (var name in new[] { "EMBEDDINGS_ENDPOINT", "EMBEDDINGS_MODEL", "EMBEDDINGS_DIMENSIONS", "EMBEDDINGS_SIMILARITY_THRESHOLD" })
    {
        if (Environment.GetEnvironmentVariable(name) is { } value)
        {
            web.WithEnvironment(name, value);
        }
    }

    if (Environment.GetEnvironmentVariable("EMBEDDINGS_KEY") is { } embeddingsKey)
    {
        web.WithEnvironment("EMBEDDINGS_KEY", builder.AddParameter("embeddings-key", () => embeddingsKey, secret: true));
    }

    // The one GitHub token Copilot jobs run under. Without it, Copilot jobs report that Copilot isn't configured.
    var copilotToken = Environment.GetEnvironmentVariable(CopilotTokenSource.EnvironmentVariable);
    switch (CopilotTokenSource.Select(builder.Configuration, copilotToken, isRunMode))
    {
        case CopilotTokenSourceKind.Parameter:
            web.WithEnvironment(CopilotTokenSource.EnvironmentVariable,
                builder.AddParameter(CopilotTokenSource.ParameterName, secret: true));
            break;
        case CopilotTokenSourceKind.Environment:
            web.WithEnvironment(CopilotTokenSource.EnvironmentVariable,
                builder.AddParameter(CopilotTokenSource.ParameterName, () => copilotToken!, secret: true));
            break;
        case CopilotTokenSourceKind.GitHubCli:
            // Resolve the optional CLI token only when the local dashboard starts.
            var ghToken = new Lazy<string?>(() =>
                CopilotTokenSource.ReadGitHubCliToken(CopilotTokenSource.RunGhAuthToken, Console.Error));
            web.WithEnvironment(CopilotTokenSource.EnvironmentVariable,
                builder.AddParameter(CopilotTokenSource.ParameterName, () => ghToken.Value!, secret: true).AsOptional());
            break;
    }

    foreach (var (parameter, providerId) in ProviderHostKeyParameters.Configured(builder.Configuration))
    {
        web.WithEnvironment(ProviderHostKeyParameters.EnvironmentVariable(providerId), builder.AddParameter(parameter, secret: true));
    }
}

builder.Build().Run();
