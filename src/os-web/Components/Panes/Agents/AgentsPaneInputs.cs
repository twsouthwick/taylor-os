using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Agents;

namespace TayOs.Components.Panes.Agents;

internal static class AgentsPaneInputs
{
    internal static IServiceCollection AddAgentsPaneInputs(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionGroup, AssistanceConnections>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAssistanceUsage, ScheduledAgentUsage>());
        return services.AddPaneView<AgentsPaneView>();
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            var user = context.Host;
            if (user.Features.Get<ICopilotSessionReader>() is not null)
                user.Features.Set<ICopilotSessionsPaneSource>(new CopilotSessionsPaneSource(user));
        }
    }

    internal sealed class AssistanceConnections(IEnumerable<IAssistanceUsage> usage) : ServiceConnectionGroup
    {
        public override string Id => "assistance";
        public override string Title => "AI and assistance";
        public override string Icon => "✦";
        public override bool ClaimsService(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
            capability == typeof(IChatClient) || typeof(IEmbeddingGenerator).IsAssignableFrom(capability));
        public override IReadOnlyList<ChangeTopic> ServiceAttentionTopics { get; } =
            [.. usage.SelectMany(source => source.ChangeTopics).Distinct()];

        public override async Task<ConnectionAttention?> ReadServiceAttentionAsync(ITayOsUser user, IntegrationProviderChoice choice,
            CancellationToken ct)
        {
            if (!choice.PreviouslyEnabled)
                return null;

            var reasons = new List<string>();
            foreach (var source in usage)
                if (await source.ReadReasonAsync(user, choice.Provider, ct) is { } reason)
                    reasons.Add(reason);
            return reasons.Count == 0 ? null :
                new(choice.Configured ? "Off" : "Not configured on this server", string.Join(" ", reasons));
        }
    }

    /// <summary>
    /// Reads the current user's journaled sessions. Another owner's session reads as not found.
    /// </summary>
    internal sealed class CopilotSessionsPaneSource(ITayOsUser user)
        : ICopilotSessionsPaneSource
    {
        private ICopilotSessionReader store => user.CopilotSessions;
        private IAgentOrchestratorService jobs => user.Jobs;

        internal const int ListLimit = 100;

        // Event text is only ever rendered as encoded text, so the JSON doesn't need HTML-safe escaping.
        private static readonly JsonSerializerOptions Indented = new()
        {
            WriteIndented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public async Task<IReadOnlyList<CopilotSessionSummary>> ListAsync(CancellationToken ct)
        {
            var sessions = await store.ListAsync(ListLimit, ct);
            if (sessions.Count == 0)
            {
                return [];
            }

            var known = (await jobs.GetAllAsync(ct)).ToDictionary(job => job.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var jobId in sessions.Select(s => s.JobId.ToString()).Distinct().Where(id => !known.ContainsKey(id)))
            {
                if (await jobs.GetByIdAsync(jobId, ct) is { } job)
                {
                    known[jobId] = job;
                }
            }

            return [.. sessions.Select(s => Summary(s, known.GetValueOrDefault(s.JobId.ToString())))];
        }

        public async Task<CopilotSessionEventPage?> ReadAsync(Guid sessionId, long afterSequence, int limit, CancellationToken ct)
        {
            if (await store.GetAsync(sessionId, ct) is not { } session)
            {
                return null;
            }

            limit = Math.Clamp(limit, 0, ICopilotSessionReader.MaxPage - 1);
            var events = await store.ReadEventsAsync(sessionId, Math.Max(afterSequence, 0), limit + 1, ct);
            var job = await jobs.GetByIdAsync(session.JobId.ToString(), ct);
            return new CopilotSessionEventPage(Summary(session, job), [.. events.Take(limit).Select(Entry)], events.Count > limit);
        }

        public string DownloadUrl(Guid sessionId) => CopilotSessionExport.Url(sessionId);

        private static CopilotSessionSummary Summary(CopilotSessionView session, WorkItemProgress? job) =>
            new(session.Id, session.JobId.ToString(), job?.Title, job?.Kind, session.Attempt, session.Agent, session.Model,
                session.Status switch
                {
                    CopilotSessionStatus.Running => CopilotSessionState.Running,
                    CopilotSessionStatus.Completed => CopilotSessionState.Completed,
                    CopilotSessionStatus.Cancelled => CopilotSessionState.Cancelled,
                    _ => CopilotSessionState.Failed
                },
                session.StartedAtUtc, session.EndedAtUtc);

        internal static CopilotSessionEntry Entry(CopilotSessionEventView e)
        {
            var kind = e.Type switch
            {
                CopilotSessionEventType.UserMessage => CopilotSessionEntryKind.UserMessage,
                CopilotSessionEventType.AssistantMessage => CopilotSessionEntryKind.AssistantMessage,
                CopilotSessionEventType.ToolCall => CopilotSessionEntryKind.ToolCall,
                CopilotSessionEventType.ToolResult => CopilotSessionEntryKind.ToolResult,
                CopilotSessionEventType.ToolFailed => CopilotSessionEntryKind.ToolFailed,
                CopilotSessionEventType.RunFailed => CopilotSessionEntryKind.RunFailed,
                _ => CopilotSessionEntryKind.ContentOmitted
            };
            if (e.Payload is not { } payload)
            {
                return new(e.Sequence, kind, e.TimestampUtc, Readable: false);
            }

            var text = e.Type switch
            {
                CopilotSessionEventType.UserMessage or CopilotSessionEventType.AssistantMessage => String(payload["text"]),
                CopilotSessionEventType.ToolCall => Json(payload["arguments"]),
                CopilotSessionEventType.ToolResult => Json(payload["result"]),
                CopilotSessionEventType.ContentOmitted => String(payload["kind"]),
                _ => String(payload["error"])
            };
            return new(e.Sequence, kind, e.TimestampUtc, String(payload["tool"]), text);
        }

        private static string? String(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

        private static string? Json(JsonNode? node) => node switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var text) => CopilotSessionRedaction.RedactJson(text),
            _ => node.ToJsonString(Indented)
        };
    }

    private sealed class ScheduledAgentUsage : IAssistanceUsage
    {
        public IReadOnlyList<ChangeTopic> ChangeTopics => [ChangeTopic.AgentSchedules];

        public async Task<string?> ReadReasonAsync(ITayOsUser user, IntegrationProvider provider, CancellationToken ct) =>
            provider.Capabilities.Contains(typeof(IChatClient)) &&
            user.Features.Get<IUserAgents>() is { } agents &&
            (await agents.Schedules.LoadAsync(ct)).Schedules.Any(schedule => schedule.Enabled)
                ? "Enabled agent schedules need this service." : null;
    }
}
