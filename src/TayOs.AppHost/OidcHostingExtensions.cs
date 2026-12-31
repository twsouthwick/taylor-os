using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace TayOs.AppHost;

internal static class OidcHostingExtensions
{
    public static IResourceBuilder<OidcClientResource>? AddMicrosoftClient(
        this IDistributedApplicationBuilder builder, string name) =>
        builder.AddOidcClient(name,
            ("client-id", "GRAPH_CLIENT_ID", false),
            ("client-secret", "GRAPH_CLIENT_SECRET", true),
            ("tenant-id", "GRAPH_TENANT_ID", false),
            ("authority", "GRAPH_AUTHORITY", false));

    public static IResourceBuilder<OidcClientResource>? AddGoogleClient(
        this IDistributedApplicationBuilder builder, string name) =>
        builder.AddOidcClient(name,
            ("client-id", "GOOGLE_CLIENT_ID", false),
            ("client-secret", "GOOGLE_CLIENT_SECRET", true));

    public static IResourceBuilder<OidcClientResource>? AddGitHubClient(
        this IDistributedApplicationBuilder builder, string name) =>
        builder.AddOidcClient(name,
            ("client-id", "GITHUB_CLIENT_ID", false),
            ("client-secret", "GITHUB_CLIENT_SECRET", true));

    public static IResourceBuilder<T> WithReference<T>(
        this IResourceBuilder<T> project, IResourceBuilder<OidcClientResource>? client)
        where T : IResourceWithEnvironment
    {
        if (client is null)
        {
            return project;
        }

        project.WithReferenceRelationship(client.Resource);
        foreach (var (variable, parameter) in client.Resource.Parameters)
        {
            project.WithEnvironment(variable, parameter);
        }

        return project;
    }

    /// <param name="localOrigin">
    /// The dashboard's own HTTPS endpoint, used in local runs when no origin is configured. A configured parameter or
    /// environment variable always wins.
    /// </param>
    public static IResourceBuilder<T> WithConnectedAccountOrigin<T>(
        this IResourceBuilder<T> project, EndpointReference? localOrigin = null)
        where T : IResourceWithEnvironment
    {
        const string variable = "TAYOS_CONNECTED_ACCOUNTS_ORIGIN";
        var origin = project.ApplicationBuilder.AddConfiguredParameter("connected-accounts-origin", variable, secret: false);
        if (origin is not null)
        {
            return project.WithEnvironment(variable, origin);
        }

        return localOrigin is null ? project : project.WithEnvironment(variable, localOrigin);
    }

    private static IResourceBuilder<OidcClientResource>? AddOidcClient(
        this IDistributedApplicationBuilder builder, string name,
        params (string Suffix, string Variable, bool Secret)[] settings)
    {
        var parameters = new Dictionary<string, IResourceBuilder<ParameterResource>>();
        foreach (var (suffix, variable, secret) in settings)
        {
            if (builder.AddConfiguredParameter($"{name}-{suffix}", variable, secret) is { } parameter)
            {
                parameters.Add(variable, parameter);
            }
        }

        // The provider is external; only its configuration parameters need to be published.
        return parameters.Count == 0 ? null
            : builder.AddResource(new OidcClientResource(name, parameters)).ExcludeFromManifest();
    }

    private static IResourceBuilder<ParameterResource>? AddConfiguredParameter(
        this IDistributedApplicationBuilder builder, string name, string variable, bool secret)
    {
        if (builder.Configuration[$"Parameters:{name}"] is not null)
        {
            return builder.AddParameter(name, secret: secret);
        }

        return Environment.GetEnvironmentVariable(variable) is { } value
            ? builder.AddParameter(name, () => value, secret: secret)
            : null;
    }
}

internal sealed class OidcClientResource(
    string name, IReadOnlyDictionary<string, IResourceBuilder<ParameterResource>> parameters) : Resource(name)
{
    public IReadOnlyDictionary<string, IResourceBuilder<ParameterResource>> Parameters { get; } = parameters;
}
