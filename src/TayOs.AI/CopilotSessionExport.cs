using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace TayOs.Ai;

/// <summary>
/// Downloads one of the signed-in owner's Copilot sessions as JSONL (#265): a session metadata line, then one line per
/// event in sequence order. Payloads are the redacted ones the journal stored. Another owner's session is not found.
/// </summary>
public static class CopilotSessionExport
{
    internal const string RoutePrefix = "/copilot-sessions";
    internal const string ContentType = "application/x-ndjson";
    internal const int PageSize = ICopilotSessionReader.MaxPage;
    private static readonly byte[] NewLine = "\n"u8.ToArray();

    public static string Url(Guid sessionId) => $"{RoutePrefix}/{sessionId:D}/export";

    // The name holds only the session ID and start time, never session content.
    public static string FileName(Guid sessionId, DateTimeOffset startedAtUtc) =>
        $"copilot-session-{sessionId:D}-{startedAtUtc.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}.jsonl";

    /// <summary>Maps the export endpoint for signed-in owners, under the host's <paramref name="authorizationPolicy"/>.</summary>
    public static IEndpointConventionBuilder MapCopilotSessionExport(this IEndpointRouteBuilder app, string authorizationPolicy) =>
        app.MapGet($"{RoutePrefix}/{{sessionId:guid}}/export", ExportAsync).RequireAuthorization(authorizationPolicy);

    private static async Task<IResult> ExportAsync(Guid sessionId, HttpContext context)
    {
        if (context.Features.Get<ITayOsUser>() is not { } user)
            return Results.Unauthorized();

        var store = user.CopilotSessions;
        if (await store.GetAsync(sessionId, context.RequestAborted) is not { } session)
        {
            return Results.NotFound();
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Stream(stream => WriteAsync(stream, session, store, context.RequestAborted),
            ContentType, FileName(session.Id, session.StartedAtUtc));
    }

    // Events are read a page at a time, so a long session is never held in memory. An active session exports the events
    // recorded by the time each page is read.
    internal static async Task WriteAsync(Stream stream, CopilotSessionView session, ICopilotSessionReader store,
        CancellationToken ct)
    {
        await using var writer = new Utf8JsonWriter(stream);
        WriteSession(writer, session);
        await NewLineAsync(writer, stream, ct);

        var after = 0L;
        while (true)
        {
            var page = await store.ReadEventsAsync(session.Id, after, PageSize, ct);
            foreach (var e in page)
            {
                writer.WriteStartObject();
                writer.WriteString("type", "event");
                writer.WriteNumber("sequence", e.Sequence);
                writer.WriteString("eventType", e.Type.ToString());
                writer.WriteString("timestamp", e.TimestampUtc);
                writer.WritePropertyName("payload");
                if (e.Payload is null)
                {
                    // The payload can no longer be decrypted; nothing else about it is exported.
                    writer.WriteNullValue();
                }
                else
                {
                    e.Payload.WriteTo(writer);
                }

                writer.WriteEndObject();
                await NewLineAsync(writer, stream, ct);
                after = e.Sequence;
            }

            if (page.Count < PageSize)
            {
                return;
            }
        }
    }

    private static void WriteSession(Utf8JsonWriter writer, CopilotSessionView session)
    {
        writer.WriteStartObject();
        writer.WriteString("type", "session");
        writer.WriteString("id", session.Id);
        writer.WriteString("jobId", session.JobId);
        writer.WriteNumber("attempt", session.Attempt);
        writer.WriteString("agent", session.Agent);
        writer.WriteString("model", session.Model);
        writer.WriteString("status", session.Status.ToString());
        writer.WriteString("startedAt", session.StartedAtUtc);
        if (session.EndedAtUtc is { } ended)
        {
            writer.WriteString("endedAt", ended);
        }
        else
        {
            writer.WriteNull("endedAt");
        }

        writer.WriteEndObject();
    }

    private static async Task NewLineAsync(Utf8JsonWriter writer, Stream stream, CancellationToken ct)
    {
        await writer.FlushAsync(ct);
        writer.Reset();
        await stream.WriteAsync(NewLine, ct);
    }
}
