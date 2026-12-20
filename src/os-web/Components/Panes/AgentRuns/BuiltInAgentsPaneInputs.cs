using System.Text.Json;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Calendar;
using TayOs.Mail;
using TayOs.Services;
using TayOs.Services.AgentRuns;
using TayOs.Services.News;

namespace TayOs.Components.Panes.AgentRuns;

internal sealed class BuiltInAgentsPaneSource(BuiltInAgentCatalog definitions, AgentRunToolBindings tools,
    AgentRunService runs, AgentSourceChoices choices) : IBuiltInAgentsPaneSource
{
    public async Task<BuiltInAgentsPage> LoadAsync(CancellationToken ct)
    {
        var catalog = tools.Catalog().ToDictionary(tool => tool.Id, StringComparer.Ordinal);
        var availableByScope = new Dictionary<Type, BuiltInSourceOption[]>();
        var cards = new List<BuiltInAgentCard>();
        foreach (var definition in definitions.Definitions)
        {
            var sources = new List<BuiltInSourceChoice>();
            foreach (var requirement in definition.Tools)
            {
                var tool = catalog[requirement.Id];
                if (!availableByScope.TryGetValue(tool.ResourceType, out var available))
                {
                    availableByScope[tool.ResourceType] = available =
                        [.. (await choices.AvailableAsync(tool.ResourceType, ct)).Select(option => option.View)];
                }
                sources.Add(new(tool.Id, AgentSourceChoices.Label(tool), tool.Description, requirement.Required, available,
                    available.All(option => option.Disabled) && !tool.HasNamedScope
                        ? AgentSourceChoices.Missing(tool.ResourceType) : null, tool.HasNamedScope));
            }
            cards.Add(new(definition.Id, definition.Version, definition.Title, definition.Description, sources,
                definition.Id == DailyBriefing.Id && definition.Version == DailyBriefing.Version ? 1 : 0)
            {
                StartsOutsideCatalog = definition.Id == NewsDigestAgent.Id
            });
        }
        return new(cards, await choices.BlockerAsync(ct));
    }

    public async Task<BuiltInAgentStart> StartAsync(string id, string version,
        IReadOnlyDictionary<string, string> selections, bool approved, CancellationToken ct)
    {
        if (!approved)
        {
            return new(null, "Confirm what can be sent to hosted Copilot before starting.");
        }
        if (await choices.BlockerAsync(ct) is { } blocked)
        {
            return new(null, blocked);
        }
        try
        {
            var definition = definitions.Get(id, version);
            var catalog = tools.Catalog().ToDictionary(tool => tool.Id, StringComparer.Ordinal);
            var targets = new List<AgentRunToolSelection>();
            foreach (var (toolId, value) in selections)
            {
                if (!definition.Tools.Any(tool => tool.Id == toolId))
                {
                    return new(null, "Choose only sources listed for this agent version.");
                }

                var tool = catalog[toolId];
                targets.Add(new(toolId, await choices.ResolveAsync(tool, value, ct)));
            }

            var snapshot = definitions.Snapshot(id, version, [.. targets]);
            return new(await runs.StartAsync(Guid.NewGuid().ToString("N"), snapshot, AgentRunTrigger.Manual, approved, ct), null);
        }
        catch (JobFailedException error)
        {
            return new(null, error.UserMessage);
        }
    }
}

internal sealed class AgentSourceChoices(IAgentInferenceConsent consent, IOptionsMonitor<AgentRunOptions> options,
    IAgentSourceAccess access, NewsSubscriptionStore news, IServiceProvider services)
{
    public async Task<string?> BlockerAsync(CancellationToken ct) => !options.CurrentValue.AllowHostedInference
        ? AgentRunJobHandler.InferenceDisabled().UserMessage
        : await consent.ReadAsync(ct) is null ? "Enable hosted inference in Agent data settings before starting." : null;

    public async Task<AgentRunTarget> ResolveAsync(AgentToolRegistration tool, string value, CancellationToken ct)
    {
        var target = tool.HasNamedScope
            ? value is { Length: > 0 and <= 512 } && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)
                ? new AgentNamedTarget(value) : null
            : (await AvailableAsync(tool.ResourceType, ct)).FirstOrDefault(option => option.View.Value == value && !option.View.Disabled)?.Target;
        return target ?? throw new JobFailedException("agent_target_access",
            $"{Label(tool)}: this source is no longer available. {Missing(tool.ResourceType)}");
    }

    public static string Value(AgentRunTarget target) => target switch
    {
        AgentOwnerTarget => "owner",
        AgentFeedTarget feed => feed.FeedId.ToString(),
        AgentAccountTarget account => account.Alias,
        AgentCalendarTarget calendar => JsonSerializer.Serialize(calendar),
        AgentNamedTarget named => named.Key,
        _ => throw new InvalidOperationException("Unknown agent source kind.")
    };

    public async Task<IReadOnlyList<SourceOption>> AvailableAsync(Type scope, CancellationToken ct)
    {
        if (scope == typeof(AgentOwnerResource))
        {
            return [new(new("owner", "My Taylor OS data"), new AgentOwnerTarget())];
        }
        if (scope == typeof(AgentFeedResource))
        {
            return [.. (await news.ListModelFeedsAsync(ct)).Select(feed =>
                new SourceOption(new(feed.Id.ToString(), feed.Title), new AgentFeedTarget(feed.Id)))];
        }
        var choices = new List<SourceOption>();
        if (scope == typeof(AgentAccountResource) && services.GetService<IInboxBriefings>() is { } inbox)
        {
            var accounts = services.GetRequiredService<ITayOsUser>().Accounts;
            foreach (var account in await accounts.ListAsync(ct))
            {
                if (!account.Access.HasFlag(ConnectedAccountAccess.MailRead))
                {
                    choices.Add(new(new(account.Alias, $"{account.DisplayName} (no read mail access)") { Disabled = true },
                        new AgentAccountTarget(account.Alias)));
                }
            }
            foreach (var mailbox in await inbox.MailboxesAsync(ct))
            {
                var target = new AgentAccountTarget(mailbox.Alias);
                if (mailbox.LastSuccessAtUtc is not null && mailbox.Status != InboxSyncStatus.Reconnect
                    && await access.ReadRevisionAsync(target, ct) is not null)
                {
                    choices.Add(new(new(mailbox.Alias, mailbox.DisplayName), target));
                }
            }
        }
        if (scope == typeof(AgentCalendarResource) && services.GetService<ICalendarAgenda>() is { } agenda)
        {
            foreach (var account in await agenda.ReadAsync(ct))
            {
                if (account.Included?.Calendars is not { Length: > 0 } calendars
                    || await access.ReadCalendarGrantAsync(account.Id, ct) is null)
                {
                    continue;
                }
                foreach (var calendar in calendars)
                {
                    var target = new AgentCalendarTarget(account.Id, calendar.Id);
                    if (calendar.Id is { Length: > 0 and <= 512 } && !calendar.Id.Any(char.IsControl))
                    {
                        choices.Add(new(new(Value(target), $"{account.Name} - {calendar.Name}"), target));
                    }
                }
            }
        }
        return choices;
    }

    public static string Label(AgentToolRegistration tool) => tool.Id switch
    {
        AgentReadToolRegistration.Mail => "Mail",
        AgentReadToolRegistration.News => "News",
        AgentReadToolRegistration.Calendar => "Calendar",
        _ => tool.Id
    };

    public static string Missing(Type scope) => scope == typeof(AgentAccountResource)
        ? "Connect a mailbox or add read mail access in Accounts, then sync it in Mail."
        : scope == typeof(AgentFeedResource) ? "Add or resume a public feed in News, then refresh it."
        : scope == typeof(AgentCalendarResource) ? "Connect a calendar in Accounts, then refresh and include it in Calendar."
        : "Check the source key and its permissions.";

    internal sealed record SourceOption(BuiltInSourceOption View, AgentRunTarget Target);
}

internal static class BuiltInAgentsPaneInputs
{
    extension(IServiceCollection services)
    {
        internal IServiceCollection AddBuiltInAgentsPaneInputs()
        {
            services.TryAddScoped<IBuiltInAgentsPaneSource, BuiltInAgentsPaneSource>();
            return services;
        }
    }
}

internal static class AgentSourceChoicesRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddAgentSourceChoices()
        {
            builder.Builder.Services.TryAddScoped<AgentSourceChoices>();
            return builder;
        }
    }
}
