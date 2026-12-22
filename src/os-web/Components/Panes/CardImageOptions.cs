using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Cards;

namespace TayOs.Components.Panes;

/// <summary>Where Adaptive Card images may load from, bound from <c>Cards:Images</c>. With nothing configured, no card image loads.</summary>
internal sealed class CardImageOptions
{
    /// <summary>Hosts whose images load directly, such as <c>images.example.com</c> or <c>*.example.com</c>.</summary>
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
            return services;
        }
    }
}
