using TayOs.Media;
using TayOs.Services;

namespace TayOs.Components.Panes.Media;

internal static class MediaPaneInputs
{
    /// <summary>Adds the Media pane when the Media module is registered.</summary>
    internal static IServiceCollection AddMediaPaneInputs(this IServiceCollection services)
    {
        var module = typeof(MediaModule).Assembly;
        if (!services.Any(service => service.ServiceType.Assembly == module))
            return services;
        return services.AddPaneView<MediaPaneView>();
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            MediaPaneSource.Attach(context.Host, context.Services);
        }
    }

    private sealed class MediaPaneSource(IUserMedia media, IConnectedAccountAccessGaps gaps) : IMediaPaneInputs
    {
        internal static void Attach(ITayOsUser user, IServiceProvider services)
        {
            if (user.Features.Get<IUserMedia>() is { } media)
                user.Features.Set<IMediaPaneInputs>(new MediaPaneSource(media,
                    ActivatorUtilities.CreateInstance<ConnectedAccountAccessGaps>(services, user)));
        }

        public async Task<MediaPaneData> ReadContinueWatchingAsync(CancellationToken ct) =>
            new(await media.ReadContinueWatchingAsync(ct), await ReadMissingAsync(ct));

        public async Task<MediaPaneData> ReadOverviewAsync(CancellationToken ct) =>
            new(await media.ReadOverviewAsync(ct), await ReadMissingAsync(ct));

        private async Task<IReadOnlyList<PaneAccessGap>> ReadMissingAsync(CancellationToken ct) =>
            [.. (await gaps.ReadMissingAsync(MediaAccountAccess.Read, ct))
                .Select(gap => new PaneAccessGap(gap.Alias, gap.DisplayName, gap.Access))];
    }
}
