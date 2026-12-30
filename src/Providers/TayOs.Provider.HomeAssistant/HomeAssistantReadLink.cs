using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Binds the read-only calendar and to-do readers on a Home Assistant account. The account policy removes any reader its
/// grant doesn't allow; binding never contacts the server.
/// </summary>
internal sealed class HomeAssistantReadLink : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<HomeAssistantAccountRow>() is not null)
        {
            context.Bind<ICalendarReadFeature>(() => new HomeAssistantCalendarReader(context.Http));
            context.Bind<ITaskReadFeature>(() => new HomeAssistantTaskReader(context.Http, context.Host.Alias));
        }
        return next();
    }
}
