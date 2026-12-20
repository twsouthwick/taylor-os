using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Calendar;
using TayOs.Data;
using TayOs.Mail;
using TayOs.Services.News;

namespace TayOs.Services.AgentRuns;

internal interface IAgentSourceAccess
{
    Task<Guid?> ReadRevisionAsync(AgentRunTarget target, CancellationToken ct);
}

internal sealed class AgentSourceAccess(IConnectedAccountStore accounts, IConnectedAccountBinder binder,
    ICalendarAgenda calendar, NewsSubscriptionStore news) : IAgentSourceAccess
{
    public async Task<Guid?> ReadRevisionAsync(AgentRunTarget target, CancellationToken ct) => target switch
    {
        AgentOwnerTarget => Guid.Empty,
        AgentAccountTarget account => await AccountRevisionAsync<IInboxChangesFeature>(account.Alias, ct),
        AgentCalendarTarget selected => await AccountRevisionAsync<ICalendarReadFeature>(selected.AccountAlias, ct) is { } revision
            && await calendar.ReadIncludedCalendarAsync(selected.AccountAlias, selected.CalendarId, ct) is not null ? revision : null,
        AgentFeedTarget feed => await news.ReadModelFeedRevisionAsync(feed.FeedId, ct),
        _ => null
    };

    private async Task<Guid?> AccountRevisionAsync<TFeature>(string alias, CancellationToken ct) where TFeature : class =>
        await accounts.GetGrantAsync(alias, ct) is { Revision: var revision } grant && grant.ConnectionId == alias
        && revision != Guid.Empty && await binder.BindAsync(grant, ct) is { } account && account.Alias == alias
        && account.Features.Get<TFeature>() is not null ? revision : null;
}

internal static class AgentSourceAccessRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddAgentSourceAccess()
        {
            builder.Builder.Services.TryAddScoped<NewsSubscriptionStore>();
            builder.Builder.Services.TryAddScoped<IAgentSourceAccess, AgentSourceAccess>();
            return builder;
        }
    }
}
