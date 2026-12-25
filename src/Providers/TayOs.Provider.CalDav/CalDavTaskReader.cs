using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Ical.Net.CalendarComponents;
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
        var budget = new ICalendarBudget();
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
                var calendar = ICalendarText.Load(data, ct);
                var time = new ICalendarTime(calendar, budget, ct);
                foreach (var todo in calendar.Todos)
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
                        todo.Description, Due(todo, time)),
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

    private static TaskDue? Due(Todo todo, ICalendarTime time)
    {
        if (todo.Due is { } due)
            return due.HasTime ? new TaskDue(new TimedDue(time.Instant(due))) : new TaskDue(new DateDue(due.Date));
        if (todo.DtStart is not { } start || todo.Duration is not { } duration)
            return null;
        if (duration.Sign < 0 || !start.HasTime && duration.HasTime)
            throw Unreadable("task duration");

        return start.HasTime ? new TaskDue(new TimedDue(time.AddDuration(start, duration)))
            : new TaskDue(new DateDue(start.Date.AddDays(ICalendarTime.Days(duration))));
    }
}
