using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;

namespace TayOs.AppHost;

internal static class NewsBrowserHostingExtensions
{
    /// <summary>
    /// Registers the publisher sign-in browser worker as its own process, separate from the dashboard. It opens a
    /// visible browser window on this machine, so it runs only for local development (run mode). The dashboard
    /// reaches it through the endpoint reference and a generated shared key; the worker gets no database or cache.
    /// </summary>
    public static IResourceBuilder<DotnetProjectResource> AddNewsBrowser(
        this IDistributedApplicationBuilder builder, IResourceBuilder<DotnetProjectResource> web)
    {
        var key = builder.AddParameter("news-browser-key", new GenerateParameterDefault { MinLength = 32, Special = false },
            secret: true, persist: true);
        var browser = builder.AddDotnetProject("news-browser", "../TayOs.NewsBrowser/TayOs.NewsBrowser.csproj")
            .WithEnvironment("NewsBrowser__Key", key);
        web.WithEnvironment("NewsBrowser__Url", browser.GetEndpoint("http"))
            .WithEnvironment("NewsBrowser__Key", key)
            .WithReferenceRelationship(browser.Resource);
        return browser;
    }
}
