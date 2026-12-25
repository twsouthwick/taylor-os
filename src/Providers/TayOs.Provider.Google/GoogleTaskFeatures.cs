using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Apis.Requests;
using Google.Apis.Tasks.v1;
using GoogleTask = Google.Apis.Tasks.v1.Data.Task;

namespace TayOs.Provider.Google;

/// <summary>
/// Reads Google Tasks with the <c>tasks.readonly</c> grant: every page of every list and its visible tasks. Deleted and
/// hidden tasks are skipped, and <c>due</c> is a date-only value, because Google Tasks drops its time of day.
/// </summary>
internal sealed class GoogleTaskReadFeature(IAccountFeatureContext context, HttpClient client) : ITaskReadFeature
{
    private const int MaxPages = 200;

    public Task<IReadOnlyList<TaskListInfo>> ListListsAsync(CancellationToken ct) =>
        ReadAsync<IReadOnlyList<TaskListInfo>>(async token =>
        {
            var lists = new List<TaskListInfo>();
            await foreach (var list in ReadPagesAsync(pageToken =>
            {
                var request = GoogleSdkSession.Tasks.Tasklists.List();
                request.MaxResults = 100;
                request.PageToken = pageToken;
                request.Fields = "items(id,title),nextPageToken";
                return request;
            }, page => (page.Items, page.NextPageToken), token, ct))
            {
                lists.Add(new(new(context.Host.Alias, GoogleTasks.Required(list.Id, "id")), list.Title ?? ""));
            }
            return lists;
        }, ct);

    public Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskListKey list, CancellationToken ct)
    {
        if (list.AccountAlias != context.Host.Alias)
        {
            throw new ArgumentException("The list belongs to another account.", nameof(list));
        }
        return ReadAsync<IReadOnlyList<TaskItem>>(async token =>
        {
            var items = new List<TaskItem>();
            await foreach (var task in ReadPagesAsync(pageToken =>
            {
                var request = GoogleSdkSession.Tasks.Tasks.List(list.ListId);
                request.MaxResults = 100;
                request.ShowCompleted = true;
                request.ShowDeleted = false;
                request.ShowHidden = false;
                // Tasks assigned from Docs or Chat are excluded by default; without them a complete read would be partial.
                request.ShowAssigned = true;
                request.PageToken = pageToken;
                request.Fields = $"items({GoogleTasks.ItemFields}),nextPageToken";
                return request;
            }, page => (page.Items, page.NextPageToken), token, ct))
            {
                // The request already excludes them, but a deleted or hidden task must never appear even if Google sends it.
                if (task.Deleted != true && task.Hidden != true)
                {
                    items.Add(GoogleTasks.ToItem(list, task));
                }
            }
            return items;
        }, ct);
    }

    private Task<T> ReadAsync<T>(Func<string, Task<T>> read, CancellationToken ct)
    {
        if (!context.IsCurrentClient)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        return context.Tokens.ReadWithRetryAsync(read, ct);
    }

    private async IAsyncEnumerable<TItem> ReadPagesAsync<TPage, TItem>(Func<string?, IClientServiceRequest<TPage>> request,
        Func<TPage, (IList<TItem>? Items, string? NextPageToken)> read, string accessToken,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct) where TPage : class
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string? pageToken = null;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages)
            {
                throw new JsonException("Google Tasks returned too many pages.");
            }
            var (items, next) = read(await GetAsync(request(pageToken), accessToken, ct));
            foreach (var item in items ?? [])
            {
                yield return item ?? throw new JsonException("Google Tasks returned an invalid item.");
            }
            pageToken = string.IsNullOrEmpty(next) ? null : next;
            if (pageToken is null)
            {
                yield break;
            }
            if (!tokens.Add(pageToken))
            {
                throw new JsonException("Google Tasks repeated a page token.");
            }
        }
    }

    private async Task<T> GetAsync<T>(IClientServiceRequest<T> request, string accessToken, CancellationToken ct) where T : class
    {
        var (status, body, error) = await GoogleSdkSession.GetAsync(client, request, accessToken, ct, ValidateItems);
        if (body is not null)
        {
            return body;
        }
        if (status == HttpStatusCode.Forbidden && GoogleTasks.IsRateLimit(error))
        {
            throw new AccountProviderException(AccountProviderFailure.Throttled);
        }
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        throw new AccountProviderException(AccountProviderFailure.Transient);
    }

    // The SDK reads "items": null as no items. A present items field must be a list, so a malformed page can't replace the
    // last good snapshot with an empty list.
    private static void ValidateItems(JsonElement root)
    {
        if (root.TryGetProperty("items", out var items) && items.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Google Tasks returned an invalid items field.");
        }
    }
}

/// <summary>Google Tasks changes with the <c>tasks</c> grant. Credentials are renewed when the write is prepared.</summary>
internal sealed class GoogleTaskWriteFeature(IAccountFeatureContext context, HttpClient client) : ITaskWriteFeature
{
    public async Task<IPreparedTaskWrite> PrepareAsync(CancellationToken ct)
    {
        // A grant issued to an earlier app registration can't be used with the current one; the owner must reconnect.
        if (!context.IsCurrentClient)
        {
            throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
        }
        return new GoogleTaskWrite(client, context.Host.Alias, await context.Tokens.GetAsync(ct));
    }
}

/// <summary>
/// Sends each change once with one token and no retry. Edits patch only the fields that changed, so subtasks, links,
/// assignment, deadlines and position stay as Google has them, and send the task's etag as an <c>If-Match</c> precondition.
/// </summary>
internal sealed class GoogleTaskWrite(HttpClient client, string alias, string accessToken) : IPreparedTaskWrite
{
    public async Task<TaskWriteResult> CreateAsync(TaskListKey list, TaskDraft draft, CancellationToken ct)
    {
        Validate(list);
        var body = new JsonObject { ["title"] = draft.Title };
        if (draft.Notes is { } notes)
        {
            body["notes"] = notes;
        }
        if (draft.Due is { } due)
        {
            body["due"] = GoogleTasks.FormatDue(due);
        }
        var request = GoogleSdkSession.Tasks.Tasks.Insert(new GoogleTask(), list.ListId);
        request.Fields = GoogleTasks.ItemFields;
        return await SendAsync(list, null, request, body, null, ct);
    }

    public async Task<TaskWriteResult> EditAsync(TaskItem current, TaskDraft updated, CancellationToken ct)
    {
        Validate(current.Key.List);
        var body = new JsonObject();
        if (updated.Title != current.Fields.Title)
        {
            body["title"] = updated.Title;
        }
        if (updated.Notes != current.Fields.Notes)
        {
            body["notes"] = updated.Notes;
        }
        if (!GoogleTasks.SameDue(updated.Due, current.Fields.Due))
        {
            body["due"] = updated.Due is { } due ? GoogleTasks.FormatDue(due) : null;
        }
        return body.Count == 0 ? current : await PatchAsync(current, body, ct);
    }

    public async Task<TaskWriteResult> SetCompletedAsync(TaskItem current, bool completed, CancellationToken ct)
    {
        Validate(current.Key.List);
        if (current.IsCompleted == completed)
        {
            return current;
        }
        // Google sets the completion time itself; reopening must clear it.
        var body = completed ? new JsonObject { ["status"] = "completed" }
            : new JsonObject { ["status"] = "needsAction", ["completed"] = null };
        return await PatchAsync(current, body, ct);
    }

    private Task<TaskWriteResult> PatchAsync(TaskItem current, JsonObject body, CancellationToken ct)
    {
        var request = GoogleSdkSession.Tasks.Tasks.Patch(new GoogleTask(), current.Key.List.ListId, current.Key.TaskId);
        request.Fields = GoogleTasks.ItemFields;
        return SendAsync(current.Key.List, current, request, body, current.Version, ct);
    }

    private async Task<TaskWriteResult> SendAsync(TaskListKey list, TaskItem? current, IClientServiceRequest<GoogleTask> request,
        JsonObject body, string? etag, CancellationToken ct)
    {
        HttpStatusCode status;
        JsonDocument? json;
        // The body is written here rather than by the SDK, which drops nulls and so couldn't clear notes or a due date.
        using (var response = await GoogleSdkSession.SendRawAsync(client, request, accessToken, ct, prepare: message =>
        {
            message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            if (etag is not null)
            {
                message.Headers.TryAddWithoutValidation("If-Match", etag);
            }
        }))
        {
            (status, json) = await InboxReaderHttp.ReadAsync(response, ct);
        }
        using (json)
        {
            if (status is >= HttpStatusCode.OK and <= (HttpStatusCode)299 && json is not null)
            {
                var task = GoogleSdkSession.Decode<GoogleTask>(GoogleSdkSession.Tasks, json.RootElement.GetRawText());
                return GoogleTasks.ToItem(list, task);
            }
            return status is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed && current is not null
                ? await ReadCurrentAsync(current, ct)
                : AccessLost(status, InboxReaderHttp.ErrorText(json)) ?? throw new AccountProviderException(AccountProviderFailure.Transient);
        }
    }

    // A rejected precondition changed nothing. Read the task as Google has it now so the owner can review it.
    private async Task<TaskWriteResult> ReadCurrentAsync(TaskItem stale, CancellationToken ct)
    {
        var request = GoogleSdkSession.Tasks.Tasks.Get(stale.Key.List.ListId, stale.Key.TaskId);
        request.Fields = GoogleTasks.ItemFields;
        var (status, body, error) = await GoogleSdkSession.GetAsync(client, request, accessToken, ct);
        if (body is null)
        {
            return AccessLost(status, error) ?? throw new AccountProviderException(AccountProviderFailure.NotFound);
        }
        if (body.Deleted == true || body.Hidden == true)
        {
            throw new AccountProviderException(AccountProviderFailure.NotFound);
        }
        return new TaskConflict(GoogleTasks.ToItem(stale.Key.List, body));
    }

    private static TaskAccessLost? AccessLost(HttpStatusCode status, string error) => status switch
    {
        HttpStatusCode.Unauthorized => new TaskAccessLost(Reconnect: true),
        HttpStatusCode.Forbidden when GoogleTasks.IsRateLimit(error) => throw new AccountProviderException(AccountProviderFailure.Throttled),
        HttpStatusCode.Forbidden => new TaskAccessLost(Reconnect: false),
        _ => null
    };

    private void Validate(TaskListKey list)
    {
        if (list.AccountAlias != alias)
        {
            throw new ArgumentException("The list belongs to another account.", nameof(list));
        }
    }
}

internal static class GoogleTasks
{
    internal const string ReadScope = "https://www.googleapis.com/auth/tasks.readonly";
    internal const string WriteScope = "https://www.googleapis.com/auth/tasks";
    internal const string ItemFields = "id,etag,title,notes,due,status,deleted,hidden";

    public static TaskItem ToItem(TaskListKey list, GoogleTask task)
    {
        var completed = task.Status switch
        {
            "completed" => true,
            "needsAction" => false,
            _ => throw new JsonException("Google Tasks returned an invalid task status.")
        };
        return new(new(list, Required(task.Id, "id")), new(task.Title ?? "", string.IsNullOrEmpty(task.Notes) ? null : task.Notes,
            ParseDue(task.Due)), completed, Required(task.ETag, "etag"));
    }

    // Google stores only the date of "due" and returns it as that day's UTC midnight. Read the written date, not an instant.
    internal static TaskDue? ParseDue(string? due)
    {
        if (due is null)
        {
            return null;
        }
        if (due.Length < 10 || !DateTimeOffset.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || !DateOnly.TryParseExact(due.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new JsonException("Google Tasks returned an invalid due date.");
        }
        return new DateDue(date);
    }

    internal static bool SameDue(TaskDue? a, TaskDue? b)
    {
        if (a is not { } x || b is not { } y)
        {
            return a is null && b is null;
        }
        return x is DateDue date ? y is DateDue other && date == other : x is TimedDue timed && y is TimedDue at && timed == at;
    }

    internal static string FormatDue(TaskDue due) => due switch
    {
        DateDue date => date.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00.000Z",
        _ => throw new ArgumentException("Google Tasks stores only a due date.", nameof(due))
    };

    internal static bool IsRateLimit(string error) =>
        error.Contains("rateLimitExceeded", StringComparison.OrdinalIgnoreCase)
        || error.Contains("userRateLimitExceeded", StringComparison.OrdinalIgnoreCase);

    internal static string Required(string? value, string field) =>
        value is { Length: > 0 } text ? text : throw new JsonException($"Google Tasks omitted a required {field} field.");
}
