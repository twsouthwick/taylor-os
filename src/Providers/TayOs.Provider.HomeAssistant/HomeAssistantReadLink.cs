using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Binds the read-only calendar reader on a Home Assistant account. The account policy removes it when the
/// grant doesn't allow it; binding never contacts the server.
/// </summary>
internal sealed class HomeAssistantReadLink : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<HomeAssistantAccountRow>() is not null)
            context.Bind<ICalendarReadFeature>(() => new HomeAssistantCalendarReader(context.Http));
        return next();
    }
}
