using System.Net.Http.Json;
using System.Text.Json;
using TayOs.Accounts;
using TayOs.Tasks;
using static TayOs.Provider.HomeAssistant.HomeAssistantApi;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Reads to-do lists through Home Assistant's response-only <c>todo.get_items</c> service, the one service this provider
/// calls, so it never reads every entity's state. Lists are read-only; any failed, malformed or oversized response fails
/// the whole read rather than returning part of it.
/// </summary>
internal sealed class HomeAssistantTaskReader(HttpClient client, string alias) : ITaskReadFeature
{
    internal const string GetItemsPath = "api/services/todo/get_items?return_response";
    internal const int MaxLists = 50;
    internal const int MaxItems = 2_000;
    private const int MaxNameLength = 200;
    private const int MaxTitleLength = 500;
    private const int MaxNotesLength = 4_000;

    private readonly Lock _gate = new();
    private Dictionary<string, IReadOnlyList<TaskItem>> _unread = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<TaskListInfo>> ListListsAsync(CancellationToken ct)
    {
        var (lists, items) = await ReadAsync(names: true, ct);
        // One service call returns every list's items; keep them for the ListTasksAsync calls that follow.
        lock (_gate)
            _unread = items;
        return lists;
    }

    public async Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskListKey list, CancellationToken ct)
    {
        if (list.AccountAlias != alias)
            throw new UnauthorizedAccessException("The task list must belong to this connected account.");

        lock (_gate)
        {
            if (_unread.Remove(list.ListId, out var unread))
                return unread;
        }
        var (_, items) = await ReadAsync(names: false, ct);
        return items.TryGetValue(list.ListId, out var read) ? read : throw new AccountProviderException(AccountProviderFailure.NotFound);
    }

    private async Task<(IReadOnlyList<TaskListInfo> Lists, Dictionary<string, IReadOnlyList<TaskItem>> Items)> ReadAsync(
        bool names, CancellationToken ct)
    {
        var items = new Dictionary<string, IReadOnlyList<TaskItem>>(StringComparer.Ordinal);
        if (!(await ReadComponentsAsync(client, ct)).Contains("todo"))
            return ([], items);

        var request = new HttpRequestMessage(HttpMethod.Post, GetItemsPath) { Content = JsonContent.Create(new { entity_id = "all" }) };
        using var json = await SendJsonAsync(client, request, ct);
        if (json.RootElement.ValueKind != JsonValueKind.Object
            || !json.RootElement.TryGetProperty("service_response", out var response) || response.ValueKind != JsonValueKind.Object)
            throw Incomplete();

        var seen = 0;
        var entities = new List<string>();
        foreach (var entry in response.EnumerateObject())
        {
            ct.ThrowIfCancellationRequested();
            // Entries for anything but a to-do entity are dropped but still count toward the limit.
            if (++seen > MaxLists)
                throw Incomplete();
            if (!IsEntity(entry.Name, "todo") || items.ContainsKey(Hash(entry.Name)))
                continue;
            var key = new TaskListKey(alias, Hash(entry.Name));
            items[key.ListId] = ReadItems(key, entry.Name, entry.Value, ct);
            entities.Add(entry.Name);
        }

        var lists = new List<TaskListInfo>(entities.Count);
        foreach (var entity in entities)
            lists.Add(new(new(alias, Hash(entity)), names ? await ReadNameAsync(entity, ct) : ObjectName(entity)));
        return (lists, items);
    }

    private static TaskItem[] ReadItems(TaskListKey list, string entity, JsonElement value, CancellationToken ct)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("items", out var array)
            || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > MaxItems)
            throw Incomplete();

        var tasks = new Dictionary<string, TaskItem>(StringComparer.Ordinal);
        foreach (var item in array.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (item.ValueKind != JsonValueKind.Object)
                throw Incomplete();
            var title = Text(item, "summary", MaxTitleLength);
            var notes = Text(item, "description", MaxNotesLength, multiline: true);
            var due = Due(Raw(item, "due"));
            var completed = string.Equals(Raw(item, "status"), "completed", StringComparison.Ordinal);
            var uid = Raw(item, "uid");
            var version = Hash($"{title}\n{notes}\n{Raw(item, "due")}\n{completed}");
            var id = !string.IsNullOrEmpty(uid) ? Hash($"{entity}\nuid\n{uid}") : Hash($"{entity}\nitem\n{version}");
            // Items without a UID have no stable identity; number repeats so each keeps a distinct ID.
            for (var repeat = 1; string.IsNullOrEmpty(uid) && tasks.ContainsKey(id); repeat++)
                id = Hash($"{entity}\nitem\n{version}\n{repeat}");
            if (!tasks.TryAdd(id, new(new(list, id), new(title ?? "Untitled task", notes, due), completed, version)))
                throw Incomplete();
        }
        return [.. tasks.Values];
    }

    private static TaskDue? Due(string? text) => text switch
    {
        null or "" => (TaskDue?)null,
        { Length: 10 } => ParseDate(text) is { } date ? new TaskDue(new DateDue(date)) : throw Incomplete(),
        _ => ParseInstant(text) is { } at ? new TaskDue(new TimedDue(at)) : throw Incomplete()
    };

    private async Task<string> ReadNameAsync(string entity, CancellationToken ct)
    {
        using var json = await GetJsonAsync(client, $"api/states/{entity}", ct);
        if (json.RootElement.ValueKind != JsonValueKind.Object
            || !string.Equals(Raw(json.RootElement, "entity_id"), entity, StringComparison.Ordinal))
            throw Incomplete();
        return json.RootElement.TryGetProperty("attributes", out var attributes)
            && Text(attributes, "friendly_name", MaxNameLength) is { } name ? name : ObjectName(entity);
    }
}
