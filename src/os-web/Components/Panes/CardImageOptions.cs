using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Cards;

namespace TayOs.Components.Panes;

/// <summary>
/// Where the server may fetch Adaptive Card images from, bound from <c>Cards:Images</c>. With nothing configured, no card
/// image loads. Approved images are cached and served by Taylor OS; the browser never loads them from these hosts.
/// </summary>
internal sealed class CardImageOptions
{
    /// <summary>Hosts whose images are fetched directly, such as <c>images.example.com</c> or <c>*.example.com</c>.</summary>
    public List<string> AllowedHosts { get; } = [];

    /// <summary>An <c>https</c> image proxy that receives other sources as its <c>url</c> query parameter.</summary>
    public Uri? ProxyUrl { get; set; }

    internal CardImagePolicy CreatePolicy() => new(AllowedHosts, ProxyUrl);
}

internal static class CardImageRegistration
{
    extension(IServiceCollection services)
    {
        internal IServiceCollection AddCardImages()
        {
            services.AddOptions<CardImageOptions>().BindConfiguration("Cards:Images")
                .Validate(options =>
                {
                    try
                    {
                        options.CreatePolicy();
                        return true;
                    }
                    catch (ArgumentException)
                    {
                        return false;
                    }
                }, "Cards:Images needs valid host names and an https ProxyUrl without credentials.")
                .ValidateOnStart();
            services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<CardImageOptions>>().Value.CreatePolicy());
            services.TryAddSingleton(TimeProvider.System);
            services.AddHttpClient(CardImageCache.HttpClientName, client =>
                {
                    client.Timeout = CardImageCache.Timeout;
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("TaylorOS");
                })
                .ConfigurePrimaryHttpMessageHandler(sp => CardImageCache.CreateHandler(sp.GetRequiredService<CardImagePolicy>().Proxy))
                // The singleton cache holds this client; its sockets rotate via PooledConnectionLifetime.
                .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
                .RemoveAllLoggers();
            services.TryAddSingleton(sp => new CardImageCache(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(CardImageCache.HttpClientName),
                sp.GetRequiredService<CardImagePolicy>(), sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<CardImageCache>>()));
            services.TryAddSingleton<ICardImageStore>(sp => sp.GetRequiredService<CardImageCache>());
            return services;
        }
    }
}
