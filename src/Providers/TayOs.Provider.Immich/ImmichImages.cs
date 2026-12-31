using System.Net;
using TayOs.Accounts;
using TayOs.Images;
using TayOs.Photos;
using TayOs.Services;

namespace TayOs.Provider.Immich;

/// <summary>
/// Opens Immich asset thumbnails and previews through the account's pinned client. Originals are never requested.
/// </summary>
internal sealed class ImmichImageFeature(HttpClient client) : IAccountImageFeature
{
    public async Task<AccountImageContent?> OpenAsync(ImageRef image, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(image);
        // Immich asset IDs are UUIDs; anything else can't name an asset and never reaches the server.
        if (!Guid.TryParseExact(image.Key, "D", out var asset))
            return null;

        var size = image.Variant == ImageVariant.Preview ? "preview" : "thumbnail";
        var response = await client.GetAsync($"api/assets/{asset:D}/thumbnail?size={size}", HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                case HttpStatusCode.TooManyRequests:
                    throw new AccountProviderException(AccountProviderFailure.Throttled);
                case >= HttpStatusCode.InternalServerError:
                    throw new AccountProviderException(AccountProviderFailure.Transient);
            }
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                return null;
            }

            var stream = await response.Content.ReadAsStreamAsync(ct);
            return new(stream, response.Content.Headers.ContentType?.MediaType)
            {
                DeclaredLength = response.Content.Headers.ContentLength
            };
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}

internal sealed class ImmichAccountFeatures : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<ImmichAccountRow>() is not null)
        {
            context.Bind<IAccountImageFeature>(() => new ImmichImageFeature(context.Http));
            context.Bind<IPhotoMemoriesFeature>(() => new ImmichPhotoMemories(context.Http));
            context.Bind<IPhotoLibraryFeature>(() => new ImmichPhotoLibrary(context.Http));
        }
        return next();
    }
}
