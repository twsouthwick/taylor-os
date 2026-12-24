using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Cards;
using TayOs.Components.Panes;
using TayOs.Services;

namespace TayOs.Components.Cards;

internal sealed class CardImageOptions
{
    public List<string> AllowedHosts { get; } = [];

    internal CardImagePolicy CreatePolicy() => new(AllowedHosts);
}

internal sealed class CardImageLinks(ICurrentUser currentUser, CardImagePolicy policy, CardImageCache cache) : ICardImageLinks
{
    public Guid? Register(Uri source) =>
        policy.Resolve(source) is { } target ? cache.Register(currentUser.User.Id, target) : null;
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
                }, "Cards:Images:AllowedHosts must contain valid host names or subdomain patterns.")
                .ValidateOnStart();
            services.TryAddSingleton(sp => sp.GetRequiredService<IOptions<CardImageOptions>>().Value.CreatePolicy());
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<CardImageFetcher>();
            services.TryAddSingleton<CardImageCache>();
            services.TryAddScoped<ICardImageLinks, CardImageLinks>();
            services.AddHttpClient(CardImageFetcher.ClientName)
                .ConfigurePrimaryHttpMessageHandler(CardImageFetcher.CreateHandler)
                .RemoveAllLoggers();
            return services;
        }
    }

    extension(WebApplication app)
    {
        internal void MapCardImages()
        {
            if (!string.IsNullOrEmpty(app.Configuration["Cards:Images:ProxyUrl"]))
            {
                app.Logger.LogWarning("Cards:Images:ProxyUrl is no longer used. Configure trusted sources with Cards:Images:AllowedHosts.");
            }

            app.MapGet($"{ICardImageLinks.RoutePrefix}/{{key:guid}}", GetAsync)
                .RequireAuthorization(OwnerIdentity.Policy).WithMetadata(new SkipStatusCodePagesAttribute());
        }
    }

    private static async Task<IResult> GetAsync(Guid key, HttpContext context, ICurrentUser currentUser, CardImageCache cache)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        var image = await cache.ReadAsync(currentUser.User.Id, key, context.RequestAborted);
        return image is null ? Results.NotFound() : Results.Bytes(image.Bytes, image.ContentType);
    }
}
