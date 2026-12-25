using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace TayOs.Provider.OpenMeteo;

/// <summary>The outbound HTTP policy for this provider's named clients. Keep it in step with the other weather providers.</summary>
internal static class WeatherHttp
{
    /// <summary>
    /// Adds a named client whose base address is the absolute HTTPS URL in <paramref name="urlSetting"/>, with a
    /// 10 second timeout, a <paramref name="maxResponseSize"/> byte response limit, no cookies, redirects, trace
    /// headers or request logging.
    /// </summary>
    public static IHttpClientBuilder AddClient(IServiceCollection services, string name, string urlSetting, int maxResponseSize) =>
        services.AddHttpClient(name, (provider, client) =>
            {
                var value = provider.GetRequiredService<IConfiguration>()[urlSetting];
                if (!Uri.TryCreate(value, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidOperationException($"{urlSetting} must be an absolute HTTPS URL.");
                client.BaseAddress = address;
                client.Timeout = TimeSpan.FromSeconds(10);
                client.MaxResponseContentBufferSize = maxResponseSize;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                ActivityHeadersPropagator = null,
            })
            .RemoveAllLoggers();

    /// <summary>Appends <paramref name="parameters"/> to <paramref name="path"/> as an encoded query string.</summary>
    public static string Query(string path, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var query = new StringBuilder(path);
        var separator = path.Contains('?') ? '&' : '?';
        foreach (var (key, value) in parameters)
        {
            query.Append(separator).Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }
        return query.ToString();
    }
}
