using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Calendar;
using TayOs.Data;
using TayOs.Mail;
using TayOs.Services.News;

namespace TayOs.Agents;

internal readonly record struct AgentSourceRevision(Guid Grant, Guid Selection = default);

internal interface IAgentSourceAccess
{
    Task<Guid?> ReadCalendarGrantAsync(string alias, CancellationToken ct);
    Task<AgentSourceRevision?> ReadRevisionAsync(AgentRunTarget target, CancellationToken ct);
}

internal sealed class AgentSourceAccess(IConnectedAccountRevisions accounts, IServiceProvider services) : IAgentSourceAccess
{
    public async Task<AgentSourceRevision?> ReadRevisionAsync(AgentRunTarget target, CancellationToken ct) => target switch
    {
        AgentOwnerTarget => new(Guid.Empty),
        AgentAccountTarget account => services.GetService<IMailContentSource>() is not null
            && await AccountRevisionAsync<IInboxChangesFeature>(account.Alias, ct) is { } grant ? new(grant) : null,
        AgentCalendarTarget selected => services.GetService<ICalendarAgenda>() is { } calendar
            && await ReadCalendarGrantAsync(selected.AccountAlias, ct) is { } grant
            && await calendar.ReadIncludedCalendarAsync(selected.AccountAlias, selected.CalendarId, ct) is { } selection
                ? new(grant, selection.Revision) : null,
        AgentFeedTarget feed => services.GetService<INewsAgentFeeds>() is { } news
            && await news.ReadRevisionAsync(feed.FeedId, ct) is { } grant ? new(grant) : null,
        _ => null
    };

    public Task<Guid?> ReadCalendarGrantAsync(string alias, CancellationToken ct) =>
        AccountRevisionAsync<ICalendarReadFeature>(alias, ct);

    private Task<Guid?> AccountRevisionAsync<TFeature>(string alias, CancellationToken ct) where TFeature : class =>
        accounts.ReadAsync<TFeature>(alias, ct);
}

internal static class AgentSourceAccessRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddAgentSourceAccess()
        {
            builder.Builder.Services.TryAddScoped<IAgentSourceAccess, AgentSourceAccess>();
            return builder;
        }
    }
}
