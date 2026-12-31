using System.Globalization;
using System.Text.Json;
using TayOs.Tasks;

namespace TayOs.Provider.GitHub;

internal sealed class GitHubTaskReader(GitHubApi api, string alias, bool includePrivate) : ITaskReadFeature
{
    private const string AssignedIssues = "assigned-issues";
    private const string ReviewRequests = "review-requests";
    private const int ListLimit = 100;
    private const int VisibilityBudget = 2 * ListLimit;
    private static readonly int[] SearchPageSizes = [50, 25, 10];
    private readonly Dictionary<string, bool> _publicRepositories = new(StringComparer.OrdinalIgnoreCase);
    private string? _login;

    public bool CanArchive => false;

    public Task<IReadOnlyList<TaskListInfo>> ListListsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Each snapshot refresh starts by enumerating the lists on its bound reader.
        _publicRepositories.Clear();
        _login = null;
        return Task.FromResult<IReadOnlyList<TaskListInfo>>(
            [new(new(alias, AssignedIssues), "Assigned issues"), new(new(alias, ReviewRequests), "Review requests")]);
    }

    public async Task<IReadOnlyList<TaskItem>> ListTasksAsync(TaskListKey list, CancellationToken ct)
    {
        if (list.AccountAlias != alias || list.ListId is not (AssignedIssues or ReviewRequests))
            throw new ArgumentException("Unknown GitHub task list.", nameof(list));

        var pull = list.ListId == ReviewRequests;
        var login = _login ??= await ReadLoginAsync(ct);
        var query = pull ? $"is:open is:pr review-requested:{login}" : $"is:open is:issue assignee:{login}";
        if (!includePrivate)
            query += " is:public";
        var encoded = Uri.EscapeDataString(query);
        foreach (var pageSize in SearchPageSizes)
        {
            // Restart at page one when shrinking pages so no ranges are skipped or reread.
            if (await SearchAsync(list, pull, encoded, pageSize, ct) is not { } hits)
                continue;

            List<TaskItem> visible = [];
            foreach (var (item, repository) in hits)
            {
                if (includePrivate || await IsPublicAsync(repository, ct))
                    visible.Add(item);
            }
            return visible;
        }
        throw new AccountProviderException(AccountProviderFailure.Transient);
    }

    private async Task<List<(TaskItem Item, string Repository)>?> SearchAsync(
        TaskListKey list, bool pull, string encoded, int pageSize, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        List<(TaskItem, string)> items = [];
        for (var page = 1; page <= ListLimit / pageSize; page++)
        {
            using var response = await api.GetWithinLimitAsync(
                $"search/issues?q={encoded}&sort=updated&order=desc&per_page={pageSize}&page={page}", ct);
            if (response is null)
                return null;
            var root = response.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("incomplete_results", out var incomplete) || incomplete.ValueKind != JsonValueKind.False
                || !root.TryGetProperty("total_count", out var total) || total.ValueKind != JsonValueKind.Number
                || !total.TryGetInt32(out var count) || count < 0
                || !root.TryGetProperty("items", out var hits) || hits.ValueKind != JsonValueKind.Array
                || hits.GetArrayLength() != Math.Clamp(count - items.Count, 0, pageSize))
                throw new AccountProviderException(AccountProviderFailure.Transient);

            foreach (var hit in hits.EnumerateArray())
            {
                var (item, repository) = ReadItem(list, hit, pull);
                if (!seen.Add(item.Key.TaskId))
                    throw new AccountProviderException(AccountProviderFailure.Transient);
                items.Add((item, repository));
            }
            if (count <= items.Count)
                break;
        }
        return items;
    }

    private async Task<string> ReadLoginAsync(CancellationToken ct)
    {
        using var user = await api.GetAsync("user", ct);
        var login = ProviderResponses.ReadString(user.RootElement, "login");
        return login is { Length: > 0 } && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? login : throw new AccountProviderException(AccountProviderFailure.Transient);
    }

    private async Task<bool> IsPublicAsync(string repository, CancellationToken ct)
    {
        if (_publicRepositories.TryGetValue(repository, out var isPublic))
            return isPublic;
        if (_publicRepositories.Count >= VisibilityBudget)
            throw new AccountProviderException(AccountProviderFailure.Throttled);

        try
        {
            using var response = await api.GetAsync($"repos/{repository}", ct);
            isPublic = ProviderResponses.ReadString(response.RootElement, "visibility") == "public";
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.NotFound)
        {
            // An inaccessible repository cannot be confirmed public.
            isPublic = false;
        }
        _publicRepositories.Add(repository, isPublic);
        return isPublic;
    }

    private static (TaskItem Item, string Repository) ReadItem(TaskListKey list, JsonElement hit, bool pull)
    {
        if (hit.ValueKind != JsonValueKind.Object || !hit.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
            || !id.TryGetInt64(out var identity) || identity <= 0
            || !hit.TryGetProperty("number", out var number) || number.ValueKind != JsonValueKind.Number
            || !number.TryGetInt64(out var itemNumber) || itemNumber <= 0
            || ProviderResponses.ReadString(hit, "title") is not { Length: > 0 } title
            || ProviderResponses.ReadString(hit, "updated_at") is not { Length: > 0 } version
            || ReadRepository(ProviderResponses.ReadString(hit, "repository_url")) is not { } repository)
            throw new AccountProviderException(AccountProviderFailure.Transient);

        const string origin = "https://github.com/";
        var expected = $"{origin}{repository}/{(pull ? "pull" : "issues")}/{itemNumber.ToString(CultureInfo.InvariantCulture)}";
        var link = string.Equals(ProviderResponses.ReadString(hit, "html_url"), expected, StringComparison.OrdinalIgnoreCase)
            ? new Uri(expected) : null;

        TaskDue? due = hit.TryGetProperty("milestone", out var milestone) && milestone.ValueKind == JsonValueKind.Object
            && milestone.TryGetProperty("due_on", out var dueOn) && dueOn.ValueKind == JsonValueKind.String
            && dueOn.TryGetDateTimeOffset(out var date)
            ? new TaskDue(new DateDue(DateOnly.FromDateTime(date.UtcDateTime))) : (TaskDue?)null;
        return (new(new(list, identity.ToString(CultureInfo.InvariantCulture)), new(title, repository, due), false, version)
        {
            Link = link,
        }, repository);
    }

    private static string? ReadRepository(string? url)
    {
        var prefix = $"{GitHubApi.BaseAddress}repos/";
        if (url?.StartsWith(prefix, StringComparison.Ordinal) != true)
            return null;
        var repository = url[prefix.Length..];
        var slash = repository.IndexOf('/');
        if (slash <= 0 || repository.AsSpan(0, slash).ContainsAnyExcept(
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-"))
            return null;
        var name = repository[(slash + 1)..];
        return name is not ("" or "." or "..") && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? repository : null;
    }
}
