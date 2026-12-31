using TayOs.Photos;
using TayOs.Services;

namespace TayOs.Components.Panes.Photos;

internal static class PhotosPaneInputs
{
    /// <summary>Adds the Photos pane when the Photos module is registered.</summary>
    internal static IServiceCollection AddPhotosPaneInputs(this IServiceCollection services) =>
        services.HasJob(PhotosJobKinds.SyncMemories) ? services.AddPaneView<PhotosPaneView>() : services;

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            PhotosPaneSource.Attach(context.Host, context.Services);
        }
    }

    private sealed class PhotosPaneSource(IUserPhotoLibrary library, IConnectedAccountAccessGaps gaps) : IPhotosPaneInputs
    {
        internal static void Attach(ITayOsUser user, IServiceProvider services)
        {
            if (user.Features.Get<IUserPhotoLibrary>() is { } library)
                user.Features.Set<IPhotosPaneInputs>(new PhotosPaneSource(library,
                    ActivatorUtilities.CreateInstance<ConnectedAccountAccessGaps>(services, user)));
        }

        public async Task<PhotosPaneData> ReadAccountsAsync(CancellationToken ct) =>
            new(await library.ReadAccountsAsync(ct), [.. (await gaps.ReadMissingAsync(PhotosAccountAccess.Read, ct))
                .Select(gap => new PaneAccessGap(gap.Alias, gap.DisplayName, gap.Access))]);

        public Task<IReadOnlyList<PhotoAlbum>> ReadAlbumsAsync(string alias, CancellationToken ct) => library.ReadAlbumsAsync(alias, ct);

        public Task<PhotoPage> ReadPageAsync(string alias, PhotoCollection collection, string? cursor, CancellationToken ct) =>
            library.ReadPageAsync(alias, collection, cursor, ct);

        public Task<IPhotoLinks?> ReadLinksAsync(string alias, CancellationToken ct) => library.ReadLinksAsync(alias, ct);

        public Task RefreshAsync(string alias, PhotoCollection collection, CancellationToken ct) =>
            library.ForgetAsync(alias, collection, ct);
    }
}
