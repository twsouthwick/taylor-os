using TayOs.Services;

namespace TayOs.Components.Panes.Calendar;

internal static class CalendarPaneInputs
{
    internal static IServiceCollection AddCalendarPaneInputs(this IServiceCollection services)
    {
        if (!services.Any(service => !service.IsKeyedService && service.ServiceType == typeof(ICalendarAgenda)))
            return services;
        return services.AddPaneView<CalendarPaneView>();
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            CalendarPaneSource.Attach(context.Host, context.Services);
        }
    }

    // Calendar and Today share this adapter; neither needs the module's internal types.
    private sealed class CalendarPaneSource(ICalendarAgenda agenda, IConnectedAccountAccessGaps gaps) : ICalendarPaneSource
    {
        internal static void Attach(ITayOsUser user, IServiceProvider services)
        {
            if (user.Features.Get<ICalendarAgenda>() is { } agenda)
                user.Features.Set<ICalendarPaneSource>(new CalendarPaneSource(agenda,
                    ActivatorUtilities.CreateInstance<ConnectedAccountAccessGaps>(services, user)));
        }

        public Task<CalendarAccount[]> ReadAsync(CancellationToken ct) => agenda.ReadAsync(ct);
        public Task<IReadOnlySet<string>> ReadUnsuccessfulSyncsAsync(CancellationToken ct) => agenda.ReadUnsuccessfulSyncsAsync(ct);

        public async Task<IReadOnlyList<PaneAccessGap>> ReadMissingReadAccessAsync(CancellationToken ct) =>
            [.. (await gaps.ReadMissingAsync(ConnectedAccountAccess.CalendarRead, ct))
                .Select(gap => new PaneAccessGap(gap.Alias, gap.DisplayName, gap.Access))];

        public Task<bool> SetIncludedAsync(string alias, string calendarId, bool included, CancellationToken ct) =>
            agenda.SetIncludedAsync(alias, calendarId, included, ct);
    }
}
