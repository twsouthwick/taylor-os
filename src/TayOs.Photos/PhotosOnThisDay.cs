using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Cards;
using TayOs.Images;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Photos;

/// <summary>Creates the user's memories store, bound to that user, for the sync job and the Today card.</summary>
internal sealed class PhotosUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var services = context.Services;
        // An override can supply a test store; the default receives the opened owner explicitly, never from DI.
        var store = services.GetService<IPhotoMemoryStore>()
            ?? services.GetRequiredService<Func<ITayOsUser, IPhotoMemoryStore>>()(user);
        user.Features.Set(new UserPhotos(store));
        user.Features.Set<IUserPhotoLibrary>(new UserPhotoLibrary(user, store, services.GetService<ISharedCache>()));
        user.SetAccountAgentToolScope<IPhotoLibraryFeature>("Photos", "Photos account",
            "Connect a Photos account with read access and allow its use in selected agents.");
        return next();
    }
}

internal sealed class UserPhotos(IPhotoMemoryStore store)
{
    public IPhotoMemoryStore Store => store;

    public static UserPhotos Of(ITayOsUser user) => user.Features.Get<UserPhotos>()
        ?? throw new InvalidOperationException("The user's photos weren't added by the Photos module.");
}

/// <summary>
/// Today's "On this day" card: up to four thumbnails per earlier year from each account's memories synced for the owner's
/// current date. It shows only photo thumbnails and years, never people or places, and nothing at all without memories.
/// </summary>
internal sealed class PhotosOnThisDayCard(TimeProvider clock) : ITodayCardContributor
{
    public const string CardId = "photos-on-this-day";

    // Each year adds up to 14 card elements, so five stay well within the card's element limit.
    internal const int MaxYearsShown = 5;

    public string Id => CardId;
    public string Title => "On this day";
    public TodayCardPlacement Placement => TodayCardPlacement.Side;
    public int Order => 0;
    public IReadOnlyList<ChangeTopic> RefreshTopics { get; } = [PhotosChangeTopics.Memories(), ChangeTopic.Account(),
        IUserDisplayPreferences.Changed];
    public string FallbackText => "On this day photos couldn't be loaded.";

    public async Task<Card?> GetCardAsync(ITayOsUser user, CancellationToken cancellationToken)
    {
        if (user.Features.Get<UserPhotos>() is not { } photos)
            return null;

        var today = await PhotoDates.TodayAsync(user, clock, cancellationToken);
        var day = today.ToString("MMMM d", CultureInfo.InvariantCulture);
        var card = Card.Create().Text("**On this day**", heading: true);
        var shown = 0;
        foreach (var source in await photos.Store.ReadSourcesAsync(cancellationToken))
        {
            if (source.SyncedFor != today || source.Memories.Count == 0)
                continue;
            // A revoked or narrowed grant no longer binds the memories feature, so its saved memories aren't shown.
            if (await user.ReadAccountAsync(source.Alias, cancellationToken) is not { } account
                || account.Features.Get<IPhotoMemoriesFeature>() is not { } memories)
                continue;

            foreach (var memory in source.Memories.Where(memory => memory.Year < today.Year && memory.Photos.Count > 0))
            {
                if (shown == MaxYearsShown)
                    break;
                var yearsAgo = today.Year - memory.Year;
                card.Text($"**{(yearsAgo == 1 ? "1 year ago" : $"{yearsAgo} years ago")}** · {memory.Year}");
                card.Columns([.. memory.Photos.Take(PhotoMemoryLimits.MaxPhotosPerYear).Select(photo =>
                {
                    var image = new AccountImageReference(source.Alias, new ImageRef(photo.Key, ImageVariant.Thumbnail, photo.Placeholder),
                        $"Photo from {day}, {memory.Year}");
                    var link = memories.WebLink(photo.Key) is { } url && CardActionRules.IsAllowedUrl(url)
                        ? CardAction.OpenUrl($"Open in {account.Provider.Label}", url)
                        : null;
                    return (Card.Create().AccountImage(image, ImageSize.Medium, link), ColumnWidth.Auto);
                })]);
                shown++;
            }
        }

        return shown == 0 ? null : card.Build(FallbackText);
    }
}
