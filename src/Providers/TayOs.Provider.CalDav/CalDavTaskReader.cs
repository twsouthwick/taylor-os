using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Ical.Net.DataTypes;
using TayOs.Accounts;
using TayOs.Provider.ICalendar;
using TayOs.Tasks;
using static TayOs.Provider.CalDav.CalDavProtocol;

namespace TayOs.Provider.CalDav;

internal sealed class CalDavTaskReader(HttpClient client, string alias) : ITaskReadFeature
{
    private const int MaxTasks = 10_000;
    private IReadOnlyDictionary<string, CalDavCollection>? _collections;

    public async Task<IReadOnlyList<TaskListInfo>> ListListsAsync(CancellationToken ct)
    {
        var collections = await DiscoverListsAsync(ct);
        return collections.Select(pair => new TaskListInfo(new(alias, pair.Key), pair.Value.Name)).ToArray();
    }

    public async Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskListKey list, CancellationToken ct)
    {
        if (list.AccountAlias != alias)
            throw new UnauthorizedAccessException("The task list must belong to this connected account.");

        var collections = _collections ?? await DiscoverListsAsync(ct);
        if (!collections.TryGetValue(list.ListId, out var collection))
            throw new AccountProviderException(AccountProviderFailure.NotFound);

        var (status, body) = await SendAsync(client, "REPORT", collection.Href, 1, CalDavDiscovery.TaskQuery(), ct);
        if (body is null)
            throw new AccountProviderException(status is HttpStatusCode.NotFound or HttpStatusCode.Gone
                ? AccountProviderFailure.NotFound : AccountProviderFailure.Incomplete);

        var tasks = new Dictionary<string, TaskItem>(StringComparer.Ordinal);
        foreach (var response in body.Responses)
        {
            ct.ThrowIfCancellationRequested();
            if (response.Status is 404 or 410 || SameResource(response.Href, collection.Href))
                continue;
            if (response.Status is < 200 or >= 300
                || response[Cal + "calendar-data"]?.Value is not { Length: > 0 } data)
                throw Unreadable("task calendar-data");

            var version = Text(response[Dav + "getetag"], 1024) ?? Hash(data);
            ICalendarText.Guard(() =>
            {
                foreach (var todo in ICalendarText.Load(data, ct).Todos)
                {
                    ct.ThrowIfCancellationRequested();
                    if (todo.IsCancelled)
                        continue;
                    if (string.IsNullOrWhiteSpace(todo.Uid))
                        throw Unreadable("task UID");
                    // Keep the master and server-provided exceptions distinct; do not generate occurrences.
                    var id = todo.RecurrenceIdentifier is { } recurrence
                        ? Hash($"{Hash(todo.Uid)}:{OccurrenceKey(recurrence.StartTime)}")
                        : Hash(todo.Uid);
                    var item = new TaskItem(new(list, id), new(
                        string.IsNullOrWhiteSpace(todo.Summary) ? "Untitled task" : todo.Summary,
                        todo.Description, Due(todo.Due)),
                        todo.Completed is not null || string.Equals(todo.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase),
                        version)
                    {
                        Priority = todo.Priority is >= 1 and <= 9 ? todo.Priority : null
                    };
                    if (tasks.Count == MaxTasks || !tasks.TryAdd(id, item))
                        throw Unreadable("task limit or duplicate");
                }
                return 0;
            });
        }
        return [.. tasks.Values];
    }

    private async Task<IReadOnlyDictionary<string, CalDavCollection>> DiscoverListsAsync(CancellationToken ct)
    {
        var home = await CalDavDiscovery.DiscoverAsync(client, ct);
        var collections = await CalDavDiscovery.ListTaskListsAsync(client, home.Home, ct)
            ?? throw new AccountProviderException(AccountProviderFailure.NotFound);
        return _collections = collections.DistinctBy(collection => Key(collection.Href))
            .ToDictionary(collection => Hash(Key(collection.Href)), StringComparer.Ordinal);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string OccurrenceKey(CalDateTime recurrence) => recurrence.HasTime
        ? recurrence.Value.ToString("O", CultureInfo.InvariantCulture) + ":" + recurrence.TzId
        : recurrence.Date.ToString("O", CultureInfo.InvariantCulture);

    private static TaskDue? Due(CalDateTime? date) => date switch
    {
        null => (TaskDue?)null,
        { HasTime: false } => new TaskDue(new DateDue(date.Date)),
        // The task contract stores an instant, not a floating time. Use UTC when no zone is supplied.
        { IsFloating: true } => new TaskDue(new TimedDue(new(date.Value, TimeSpan.Zero))),
        _ => new TaskDue(new TimedDue(new(date.AsUtc, TimeSpan.Zero)))
    };
}
