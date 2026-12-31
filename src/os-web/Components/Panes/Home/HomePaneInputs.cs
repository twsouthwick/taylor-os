using TayOs.Home;
using TayOs.Services;

namespace TayOs.Components.Panes.Home;

internal static class HomePaneInputs
{
    internal static IServiceCollection AddHomePaneInputs(this IServiceCollection services)
    {
        if (!services.HasJob(HomeJobKinds.Refresh))
            return services;
        return services.AddPaneView<HomePaneView>().AddPaneView<HomeDevicesPaneView>();
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            HomePaneSource.Attach(context.Host, context.Services);
        }
    }

    private sealed class HomePaneSource(IUserHome home, IConnectedAccountAccessGaps gaps) : IHomePaneInputs
    {
        internal static void Attach(ITayOsUser user, IServiceProvider services)
        {
            if (user.Features.Get<IUserHome>() is { } home)
                user.Features.Set<IHomePaneInputs>(new HomePaneSource(home,
                    ActivatorUtilities.CreateInstance<ConnectedAccountAccessGaps>(services, user)));
        }

        public async Task<HomePaneData> ReadAsync(CancellationToken ct)
        {
            var accounts = await home.ReadAsync(ct);
            var missing = await gaps.ReadMissingAsync(HomeAccountAccess.Read, ct);
            return new(accounts, missing.Select(gap => new PaneAccessGap(gap.Alias, gap.DisplayName, gap.Access)).ToArray());
        }

        public Task<IReadOnlyList<HomeEntityMatch>> SearchAsync(string alias, string query, CancellationToken ct) =>
            home.SearchAsync(alias, query, ct);

        public Task<HomeAddResult> AddAsync(string alias, string entityId, bool confirmSensitive, CancellationToken ct) =>
            home.AddAsync(alias, entityId, confirmSensitive, ct);

        public Task<bool> RemoveAsync(string alias, string entityId, CancellationToken ct) => home.RemoveAsync(alias, entityId, ct);

        public Task<bool> SetRoomAsync(string alias, string entityId, string? room, CancellationToken ct) =>
            home.SetRoomAsync(alias, entityId, room, ct);
    }
}
