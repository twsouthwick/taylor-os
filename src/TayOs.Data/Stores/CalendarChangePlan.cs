using System.Text.Json;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record CalendarConnection(string Alias, Guid Revision, long Generation);

internal sealed record CalendarChangePlan(Guid Owner, Guid PreviewId, DateTimeOffset Expires,
    CalendarChangeRequest Request, CalendarConnection Destination, CalendarConnection? Source,
    CalendarChangeSet Changes)
{
    public JobResult InitialApplyResult() => new(Changes.Actions.Select(action =>
        new TabSummary(action.Key, action.Title, "Untouched", $"{action.Label}: {action.Details}", "Calendar")).ToArray(), [], 0, 0);
}
