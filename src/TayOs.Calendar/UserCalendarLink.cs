using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Calendar;

internal sealed class UserCalendarLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var services = context.Services;
        var store = ActivatorUtilities.CreateInstance<CalendarStore>(services, user);
        var cache = new CalendarAgendaCache(user.Id, services.GetRequiredService<ISharedCache>());
        user.Features.Set(new UserCalendarStores(store, cache,
            ActivatorUtilities.CreateInstance<CalendarChangePlans>(services, store),
            ActivatorUtilities.CreateInstance<CalendarChangeSafety>(services, store)));
        user.Features.Set<ICalendarAgenda>(ActivatorUtilities.CreateInstance<CalendarAgenda>(services, store, cache, user));
        // The legacy revision service resolves the scoped user, which isn't published until the chain returns.
        user.Features.Set<ICalendarAgentScope>(new CalendarAgentScope(user, services.GetRequiredService<IConnectedAccountRevisions>));
        user.SetAgentToolScope<AgentCalendarResource>(() => new CalendarAgentToolScope(user.Id, user.CalendarAgentScope));
        return next();
    }
}

internal sealed record UserCalendarStores(
    CalendarStore Store, CalendarAgendaCache Cache, CalendarChangePlans Plans, CalendarChangeSafety Safety)
{
    internal static UserCalendarStores Of(ITayOsUser user) => user.Features.Get<UserCalendarStores>()
        ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with Calendar stores.");
}
