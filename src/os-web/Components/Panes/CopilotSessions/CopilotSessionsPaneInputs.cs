using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes.CopilotSessions;

internal static class CopilotSessionsPaneInputs
{
    internal static IServiceCollection AddCopilotSessionsPaneInputs(this IServiceCollection services)
    {
        services.TryAddScoped<ICopilotSessionsPaneSource, CopilotSessionsPaneSource>();
        return services;
    }
}

/// <summary>
/// Reads the current user's journaled Copilot sessions (#263) for the pane. Every read is scoped to the user, so another
/// owner's session reads as not found.
/// </summary>
internal sealed class CopilotSessionsPaneSource(ICopilotSessionReader store, IAgentOrchestratorService jobs)
    : ICopilotSessionsPaneSource
{
    internal const int ListLimit = 100;
    private const int SerializedToolMaxDepth = 256;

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
        JsonValue value when value.TryGetValue<string>(out var text) => RedactSerializedToolData(text),
        _ => node.ToJsonString(Indented)
    };

    private static string RedactSerializedToolData(string text)
    {
        JsonElement parsed;
        try
        {
            parsed = JsonElement.Parse(text, new JsonDocumentOptions { MaxDepth = SerializedToolMaxDepth });
        }
        catch (JsonException)
        {
            return text;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = SerializedToolMaxDepth });
        try
        {
            WriteRedacted(writer, parsed);
            writer.Flush();
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        catch (InvalidOperationException)
        {
            // A malformed Unicode escape can fail during decoding, after the JSON has been parsed.
            return CopilotSessionRedaction.Redacted;
        }
    }

    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject())
                {
                    var name = property.Name;
                    writer.WritePropertyName(CopilotSessionRedaction.Redact(name));
                    if (CopilotSessionRedaction.IsSecretName(name))
                    {
                        writer.WriteStringValue(CopilotSessionRedaction.Redacted);
                    }
                    else
                    {
                        WriteRedacted(writer, property.Value);
                    }
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var child in value.EnumerateArray())
                {
                    WriteRedacted(writer, child);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(CopilotSessionRedaction.Redact(value.GetString()!));
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
