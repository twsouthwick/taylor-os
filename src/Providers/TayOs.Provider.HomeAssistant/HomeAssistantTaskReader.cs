using System.Net.Http.Json;
using System.Text.Json;
using TayOs.Accounts;
using TayOs.Tasks;
using static TayOs.Provider.HomeAssistant.HomeAssistantApi;

namespace TayOs.Provider.HomeAssistant;

/// <summary>
/// Reads to-do lists through Home Assistant's response-only <c>todo.get_items</c> service, the one service this provider
/// calls. The service silently skips unavailable entities, so the lists to expect come from one pass over
/// <c>/api/states</c> that keeps only to-do entities. Lists are read-only; an offline list, a missing list or any failed,
/// malformed or oversized response fails the whole read so a refresh never records part of the lists as complete.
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
        var (lists, items) = await ReadAsync(ct);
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
        var (_, items) = await ReadAsync(ct);
        return items.TryGetValue(list.ListId, out var read) ? read : throw new AccountProviderException(AccountProviderFailure.NotFound);
    }

    private async Task<(IReadOnlyList<TaskListInfo> Lists, Dictionary<string, IReadOnlyList<TaskItem>> Items)> ReadAsync(
        CancellationToken ct)
    {
        var items = new Dictionary<string, IReadOnlyList<TaskItem>>(StringComparer.Ordinal);
        if (!(await ReadComponentsAsync(client, ct)).Contains("todo"))
            return ([], items);

        var inventory = await ReadInventoryAsync(ct);
        if (inventory.Count == 0)
            return ([], items);
        // An offline list would be left out of the service response; keep the last good snapshot instead.
        if (inventory.Values.Any(list => !list.Available))
            throw new AccountProviderException(AccountProviderFailure.Transient);

        var request = new HttpRequestMessage(HttpMethod.Post, GetItemsPath)
        {
            Content = JsonContent.Create(new { entity_id = inventory.Keys.ToArray() })
        };
        using var json = await SendJsonAsync(client, request, ct);
        if (json.RootElement.ValueKind != JsonValueKind.Object
            || !json.RootElement.TryGetProperty("service_response", out var response) || response.ValueKind != JsonValueKind.Object)
            throw Incomplete();

        var seen = 0;
        foreach (var entry in response.EnumerateObject())
        {
            ct.ThrowIfCancellationRequested();
            // Entries for anything but a requested to-do list are dropped but still count toward the limit.
            if (++seen > MaxLists)
                throw Incomplete();
            if (!inventory.ContainsKey(entry.Name) || items.ContainsKey(Hash(entry.Name)))
                continue;
            items[Hash(entry.Name)] = ReadItems(new(alias, Hash(entry.Name)), entry.Name, entry.Value, ct);
        }
        if (items.Count != inventory.Count)
            throw Incomplete();

        return ([.. inventory.Select(pair => new TaskListInfo(new(alias, Hash(pair.Key)), pair.Value.Name))], items);
    }

    /// <summary>
    /// Finds every to-do entity in one forward pass over the states. Other entities are skipped token by token; for a to-do
    /// entity only its ID, friendly name and availability are kept. Nothing is stored, cached or logged.
    /// </summary>
    private async Task<Dictionary<string, (string Name, bool Available)>> ReadInventoryAsync(CancellationToken ct)
    {
        var body = await SendAsync(client, new HttpRequestMessage(HttpMethod.Get, "api/states"), ct);
        try
        {
            return ParseInventory(body, ct);
        }
        catch (JsonException)
        {
            // Parser messages can quote the response; keep them out of the exception.
            throw Incomplete();
        }
    }

    private static Dictionary<string, (string Name, bool Available)> ParseInventory(ReadOnlySpan<byte> body, CancellationToken ct)
    {
        var lists = new Dictionary<string, (string Name, bool Available)>(StringComparer.Ordinal);
        var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = 32 });
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw Incomplete();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            ct.ThrowIfCancellationRequested();
            if (reader.TokenType != JsonTokenType.StartObject)
                throw Incomplete();
            string? entity = null, state = null, name = null;
            var other = false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var property = reader.GetString();
                reader.Read();
                if (other)
                    reader.Skip();
                else if (property == "entity_id")
                {
                    entity = reader.TokenType == JsonTokenType.String ? reader.GetString() : throw Incomplete();
                    // Home Assistant writes entity_id first, so the rest of any other entity is skipped unread.
                    other = !IsEntity(entity, "todo");
                }
                else if (property == "state" && reader.TokenType == JsonTokenType.String)
                    state = reader.GetString();
                else if (property == "attributes" && reader.TokenType == JsonTokenType.StartObject)
                    name = FriendlyName(ref reader);
                else
                    reader.Skip();
            }
            if (reader.TokenType != JsonTokenType.EndObject)
                throw Incomplete();
            if (other || entity is null)
                continue;
            if (lists.Count == MaxLists || lists.ContainsKey(entity))
                throw Incomplete();
            lists[entity] = (name is not null && Clean(name, MaxNameLength) is { } clean ? clean : ObjectName(entity),
                state is not (null or "unavailable" or "unknown"));
        }
        if (reader.TokenType != JsonTokenType.EndArray || reader.Read())
            throw Incomplete();
        return lists;
    }

    private static string? FriendlyName(ref Utf8JsonReader reader)
    {
        string? name = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isName = reader.ValueTextEquals("friendly_name"u8);
            reader.Read();
            if (isName && reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 4 * MaxNameLength)
                name = reader.GetString();
            else
                reader.Skip();
        }
        return name;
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
}
