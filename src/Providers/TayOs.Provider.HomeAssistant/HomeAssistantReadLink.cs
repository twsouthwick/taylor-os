using TayOs.Accounts;
using TayOs.Calendar;
using TayOs.Services;
using TayOs.Tasks;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Binds the read-only calendar and to-do readers on a Home Assistant account. The account policy removes any reader its
/// grant doesn't allow; binding never contacts the server. The to-do reader needs the host's socket connector, which is
/// only available while this link runs, so it is captured here.
/// </summary>
internal sealed class HomeAssistantReadLink : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<HomeAssistantAccountRow>() is not null)
        {
            context.Bind<ICalendarReadFeature>(() => new HomeAssistantCalendarReader(context.Http));
            if (context.Host.Features.Get<ICredentialSocketConnector>() is { } connector)
                context.Bind<ITaskReadFeature>(() => new HomeAssistantTaskReader(context.Http, connector, context.Host.Alias));
        }
        return next();
    }
}
