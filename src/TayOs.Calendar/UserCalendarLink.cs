using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
        // An override can supply a test store; the default receives the opened owner explicitly, never from DI.
        var store = services.GetService<ICalendarStore>() ?? services.GetRequiredService<Func<ITayOsUser, ICalendarStore>>()(user);
        var cache = new CalendarAgendaCache(user.Id, services.GetRequiredService<ISharedCache>());
        user.Features.Set(new UserCalendarStores(store, cache,
            ActivatorUtilities.CreateInstance<CalendarChangePlans>(services, store),
            ActivatorUtilities.CreateInstance<CalendarChangeSafety>(services, store)));
        user.Features.Set<ICalendarAgenda>(ActivatorUtilities.CreateInstance<CalendarAgenda>(services, store, cache, user));
        user.Features.Set<ICalendarAgentScope>(new CalendarAgentScope(user));
        user.SetAgentToolScope<AgentCalendarResource>(() => new CalendarAgentToolScope(user.Id, user.CalendarAgentScope));
        return next();
    }
}

internal sealed record UserCalendarStores(
    ICalendarStore Store, CalendarAgendaCache Cache, CalendarChangePlans Plans, CalendarChangeSafety Safety)
{
    internal static UserCalendarStores Of(ITayOsUser user) => user.Features.Get<UserCalendarStores>()
        ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with Calendar stores.");
}

internal static class CalendarUserRegistration
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Adds the Calendar owner link to the user chain.</summary>
        internal ITayOsBuilder AddCalendarUser()
        {
            builder.Builder.Services.TryAddSingleton<Func<ITayOsUser, ICalendarStore>>(services =>
                user => ActivatorUtilities.CreateInstance<CalendarStore>(services, user));
            return builder.AddFeatureProvider<IUserFeatureContext, UserCalendarLink>();
        }
    }
}
