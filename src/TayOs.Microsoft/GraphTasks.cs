using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Graph.Models;
using Microsoft.Kiota.Abstractions;
using TayOs.Tasks;

namespace TayOs.Providers.Microsoft;

internal sealed class GraphTaskReader(HttpClient http, string alias, IAccessTokenSource tokens, bool isCurrentClient) : ITaskReadFeature
{
    public Task<IReadOnlyList<TaskListInfo>> ListListsAsync(CancellationToken ct) =>
        ReadAsync(graph => graph.Client.Me.Todo.Lists.ToGetRequestInformation(),
            row => new TaskListInfo(new(alias, GraphTasks.RequiredText(row, "id")), GraphTasks.RequiredText(row, "displayName")), ct);

    public Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskListKey list, CancellationToken ct)
    {
        var listId = GraphTasks.ListId(list, alias);
        return ReadAsync(graph => graph.Client.Me.Todo.Lists[listId].Tasks.ToGetRequestInformation(),
            row => GraphTasks.ReadTask(row, list), ct);
    }

    private Task<IReadOnlyList<T>> ReadAsync<T>(Func<GraphSdkSession, RequestInformation> start, Func<JsonElement, T> map,
        CancellationToken ct)
    {
        GraphTasks.RequireCurrentClient(isCurrentClient);
        return tokens.ReadWithRetryAsync<IReadOnlyList<T>>(async token =>
        {
            var graph = new GraphSdkSession(http, token);
            var request = start(graph);
            var path = PagingPath(request.URI);
            var visited = new HashSet<string>(StringComparer.Ordinal) { request.URI.Query };
            List<T> items = [];
            while (true)
            {
                using var response = await graph.SendRawAsync(request, ct);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                var page = await GraphTasks.ReadResponseAsync(response, ct);
                if (GraphTasks.Value(page, "value") is not { ValueKind: JsonValueKind.Array } rows)
                    throw new GraphPayloadException("$.value");
                foreach (var row in rows.EnumerateArray())
                    items.Add(map(row));

                var next = GraphTasks.Value(page, "@odata.nextLink");
                if (next.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                    return items;
                if (next.ValueKind != JsonValueKind.String || !Uri.TryCreate(next.GetString(), UriKind.Absolute, out var uri)
                    || !GraphSdkSession.IsGraphPagingEndpoint(uri) || PagingPath(uri) != path || !visited.Add(uri.Query))
                    throw new GraphPayloadException("$['@odata.nextLink']");
                request = GraphSdkSession.Get(uri);
            }
        }, ct);
    }

    private static string PagingPath(Uri uri) =>
        GraphSdkSession.CollectionPagingPath(uri.AbsolutePath, "lists", "tasks");
}

internal sealed class GraphTaskWriter(HttpClient http, string alias, IAccessTokenSource tokens, bool isCurrentClient) : ITaskWriteFeature
{
    public async Task<IPreparedTaskWrite> PrepareAsync(CancellationToken ct)
    {
        GraphTasks.RequireCurrentClient(isCurrentClient);
        return new PreparedWrite(new GraphSdkSession(http, await tokens.GetAsync(ct)), alias);
    }

    private sealed class PreparedWrite(GraphSdkSession graph, string alias) : IPreparedTaskWrite
    {
        public Task<TaskWriteResult> CreateAsync(TaskListKey list, TaskDraft draft, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(draft.Title);
            var fields = new Dictionary<string, object?> { ["title"] = draft.Title };
            if (draft.Notes is not null)
                fields["body"] = Body(draft.Notes);
            if (draft.Due is { } due)
                fields["dueDateTime"] = Due(due);
            var request = graph.Client.Me.Todo.Lists[GraphTasks.ListId(list, alias)].Tasks.ToPostRequestInformation(new TodoTask());
            return SendAsync(request, fields, list, null, ct);
        }

        public Task<TaskWriteResult> EditAsync(TaskItem current, TaskDraft updated, CancellationToken ct)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(updated.Title);
            Dictionary<string, object?> fields = [];
            if (updated.Title != current.Fields.Title)
                fields["title"] = updated.Title;
            if (updated.Notes != current.Fields.Notes)
                fields["body"] = Body(updated.Notes);
            if (!EqualityComparer<TaskDue?>.Default.Equals(updated.Due, current.Fields.Due))
                fields["dueDateTime"] = updated.Due is { } due ? Due(due) : null;
            return PatchAsync(current, fields, ct);
        }

        public Task<TaskWriteResult> SetCompletedAsync(TaskItem current, bool completed, CancellationToken ct) =>
            PatchAsync(current, new() { ["status"] = completed ? "completed" : "notStarted" }, ct);

        private Task<TaskWriteResult> PatchAsync(TaskItem current, Dictionary<string, object?> fields, CancellationToken ct)
        {
            var list = current.Key.List;
            var tasks = graph.Client.Me.Todo.Lists[GraphTasks.ListId(list, alias)].Tasks;
            var request = tasks[GraphTasks.Segment(current.Key.TaskId)].ToPatchRequestInformation(new TodoTask());
            request.Headers.Add("If-Match", GraphTasks.ETag(current.Version).ToString());
            return SendAsync(request, fields, list, current, ct);
        }

        private async Task<TaskWriteResult> SendAsync(RequestInformation request, Dictionary<string, object?> fields,
            TaskListKey list, TaskItem? current, CancellationToken ct)
        {
            // Explicit null clears the due date; omitted fields must not be written back.
            using var body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(fields));
            request.SetStreamContent(body, "application/json");
            // TaskMutations fences the grant and revision under the owner lock across this call.
            ct.ThrowIfCancellationRequested();
            using var response = await graph.SendRawAsync(request, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    return new TaskAccessLost(Reconnect: true);
                case HttpStatusCode.Forbidden:
                    return new TaskAccessLost(Reconnect: false);
                case HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed when current is not null:
                    // Graph rejected this version. The module invalidates the snapshot before any further edits.
                    return new TaskConflict(current);
                case HttpStatusCode.Accepted:
                    throw new HttpRequestException("Microsoft To Do did not confirm the change.", null, response.StatusCode);
            }
            var task = GraphTasks.ReadTask(await GraphTasks.ReadResponseAsync(response, ct), list);
            if (current is not null && task.Key != current.Key)
                throw new GraphPayloadException("$.id");
            return task;
        }

        private static object Body(string? notes) => new
        {
            contentType = "html",
            content = WebUtility.HtmlEncode(notes ?? "").ReplaceLineEndings("<br>")
        };

        private static object Due(TaskDue due) => due is DateDue date
            ? new { dateTime = date.Date.ToDateTime(TimeOnly.MinValue).ToString("s", CultureInfo.InvariantCulture), timeZone = "UTC" }
            : throw new ArgumentException("Only a date-only due date can be written to Microsoft To Do.", nameof(due));
    }
}

internal static class GraphTasks
{
    public static string ListId(TaskListKey list, string alias) =>
        list.AccountAlias == alias ? Segment(list.ListId)
            : throw new UnauthorizedAccessException("The task list must belong to this connected account.");

    public static string Segment(string id) =>
        string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.Any(char.IsControl)
            ? throw new ArgumentException("Invalid Microsoft To Do ID.", nameof(id)) : id;

    public static EntityTagHeaderValue ETag(string value) =>
        EntityTagHeaderValue.TryParse(value, out var tag) && tag.Tag != "*"
            ? tag : throw new GraphPayloadException("$['@odata.etag']");

    public static void RequireCurrentClient(bool isCurrentClient)
    {
        if (!isCurrentClient)
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
    }

    public static async Task<JsonElement> ReadResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new AccountProviderException(AccountProviderFailure.Throttled);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.Clone();
    }

    public static TaskItem ReadTask(JsonElement row, TaskListKey list) =>
        new(new(list, RequiredText(row, "id")),
            new(RequiredText(row, "title"), ReadNotes(Value(row, "body")), ReadDue(Value(row, "dueDateTime"))),
            RequiredText(row, "status") switch
            {
                "completed" => true,
                "notStarted" or "inProgress" or "waitingOnOthers" or "deferred" => false,
                _ => throw new GraphPayloadException("$.status")
            }, ETag(RequiredText(row, "@odata.etag")).ToString());

    private static string? ReadNotes(JsonElement body)
    {
        if (body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        var content = RequiredText(body, "content", allowEmpty: true);
        return RequiredText(body, "contentType") switch
        {
            "text" => content,
            "html" => PlainText(content),
            _ => throw new GraphPayloadException("$.body.contentType")
        };
    }

    private static string PlainText(string html)
    {
        using var document = new HtmlParser(new HtmlParserOptions { IsScripting = false }).ParseDocument(html);
        foreach (var node in document.QuerySelectorAll("script, style, template, noscript, iframe, object, svg, [hidden]"))
            node.Remove();
        foreach (var node in document.QuerySelectorAll("br, p, div, li, tr, blockquote, h1, h2, h3, h4, h5, h6"))
            node.After(document.CreateTextNode("\n"));
        return document.Body?.TextContent.TrimEnd('\n') ?? "";
    }

    private static TaskDue? ReadDue(JsonElement due)
    {
        if (due.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        var zoneId = RequiredText(due, "timeZone");
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone))
            throw new GraphPayloadException("$.dueDateTime.timeZone");
        var value = RequiredText(due, "dateTime");
        const string localFormat = "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF";
        if (DateTimeOffset.TryParseExact(value, localFormat + "K", CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)
            && value.Length > 19 && value.AsSpan(19).ContainsAny('Z', '+', '-'))
        {
            var zoned = TimeZoneInfo.ConvertTime(instant, zone);
            return zoned.TimeOfDay == TimeSpan.Zero
                ? new TaskDue(new DateDue(DateOnly.FromDateTime(zoned.DateTime))) : new TaskDue(new TimedDue(zoned));
        }
        if (!DateTime.TryParseExact(value, localFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            throw new GraphPayloadException("$.dueDateTime.dateTime");
        if (local.TimeOfDay == TimeSpan.Zero)
            return new TaskDue(new DateDue(DateOnly.FromDateTime(local)));
        if (zone.IsInvalidTime(local))
            throw new GraphPayloadException("$.dueDateTime.dateTime");
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new TaskDue(new TimedDue(new DateTimeOffset(local, offset)));
    }

    public static JsonElement Value(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? value : default;

    public static string RequiredText(JsonElement row, string name, bool allowEmpty = false) =>
        Value(row, name) is { ValueKind: JsonValueKind.String } value && value.GetString() is { } text
            && (allowEmpty || text.Length > 0) ? text : throw new GraphPayloadException($"$.{name}");
}
