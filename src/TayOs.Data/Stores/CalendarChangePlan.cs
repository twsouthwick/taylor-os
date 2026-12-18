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

internal sealed record CalendarChangeSet(string DestinationName, string? SourceName,
    CalendarChange[] Actions, string[] Notes);

internal sealed record CalendarChange(string Key, string Label, string Title, string Details,
    string? EventId = null, string? ETag = null, JsonElement? Body = null,
    string? MasterKey = null, string? MasterId = null, string? Slot = null, string? Zone = null,
    string? ExpectedTag = null, bool Series = false);
