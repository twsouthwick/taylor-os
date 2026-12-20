using System.Globalization;
using System.Text.Json;

namespace TayOs.Providers.Microsoft;

internal sealed partial class GraphCalendarChanges
{
    private sealed record SeriesState(JsonElement Master, JsonElement[] Exceptions, string[] Cancelled);
    private sealed record SeriesEdit(string Id, string Slot, JsonElement Fields);
    private sealed record SeriesContent(JsonElement Fields, JsonElement Recurrence, SeriesEdit[] Edits, string[] Cancelled);

    private async Task<SeriesState> ReadMaster(Calendar calendar, string id, CancellationToken ct)
    {
        var master = await ReadEvent(calendar, id, MasterFields, ct,
            expand: $"exceptionOccurrences($select={Fields}),{TagExpansion}");
        var exceptions = NullableArray(master, "exceptionOccurrences").ToList();
        var cancelled = NullableArray(master, "cancelledOccurrences").Select(value =>
            CancellationDate(value.ValueKind == JsonValueKind.String ? value.GetString() : null))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (Text(master, "type") != "seriesMaster" || exceptions.Count + cancelled.Length > EventLimit)
        {
            throw Unsupported();
        }
        var next = Value(master, "exceptionOccurrences@odata.nextLink");
        if (next.ValueKind == JsonValueKind.String)
        {
            // The v1.0 SDK has no exceptionOccurrences builder; its continuation stays under the master event's path.
            var inlinePath = Events(calendar)[Segment(id)].ToGetRequestInformation().URI.AbsolutePath + "/exceptionOccurrences";
            var mailboxPath = calendar.Graph.Client.Me.Events[Segment(id)].ToGetRequestInformation().URI.AbsolutePath
                + "/exceptionOccurrences";
            exceptions.AddRange(await Pages(calendar, Continuation(next.GetString()!), "UTC",
                EventLimit - exceptions.Count - cancelled.Length, ct, inlinePath, mailboxPath));
        }
        else if (next.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            throw Unsupported();
        }

        var sorted = Unique(exceptions).ToArray();
        if (sorted.Length != exceptions.Count || sorted.Any(row => Text(row, "type") != "exception"
            || (Text(row, "seriesMasterId") is { } parent && parent != id) || True(row, "isCancelled")))
        {
            throw Unsupported();
        }
        return new(master, sorted, cancelled);
    }

    private static JsonElement[] NullableArray(JsonElement item, string name) => Value(item, name) switch
    {
        { ValueKind: JsonValueKind.Array } value => value.EnumerateArray().ToArray(),
        { ValueKind: JsonValueKind.Null } => [],
        _ => throw new CalendarChangeFailureException("calendar_unsupported",
            "Microsoft did not return recurrence exception and cancellation data."),
    };

    private static void VerifyMaster(SeriesState state, string tag)
    {
        VerifyTarget(state.Master, Id(state.Master), "seriesMaster", tag);
        if (state.Exceptions.Any(row => !Appointment(row)))
        {
            throw Stale();
        }
    }

    private async Task<SeriesContent> ReadSeries(Calendar calendar, SeriesState state, CancellationToken ct)
    {
        var zone = Text(state.Master, "originalStartTimeZone") ?? throw Unsupported();
        var fields = await CopyFields(calendar, state.Master, ct, zone);
        var recurrence = Recurrence(state.Master, zone);
        if (Text(Value(fields, "start"), "dateTime")![..10] != Text(Value(recurrence, "range"), "startDate"))
        {
            throw Unsupported();
        }
        var edits = new SortedDictionary<string, SeriesEdit>(StringComparer.Ordinal);
        foreach (var row in state.Exceptions)
        {
            var slot = await ResolveOriginal(calendar, row, ct);
            var edit = new SeriesEdit(Id(row), Format(slot), await CopyFields(calendar, row, ct,
                True(row, "isAllDay") ? Text(row, "originalStartTimeZone") ?? throw Unsupported() : null));
            if (!edits.TryAdd(edit.Slot, edit))
            {
                throw Unsupported();
            }
            var recurrenceZone = Text(Value(recurrence, "range"), "recurrenceTimeZone")!;
            if (state.Cancelled.Contains(SlotDate(slot, recurrenceZone), StringComparer.Ordinal))
            {
                throw Unsupported();
            }
        }
        return new(fields, recurrence, [.. edits.Values], state.Cancelled);
    }

    private async Task<DateTimeOffset> ResolveOriginal(Calendar calendar, JsonElement item, CancellationToken ct)
    {
        if (Original(item) is { } value)
        {
            return value;
        }
        if (Text(item, "type") is not ("occurrence" or "exception"))
        {
            throw Unsupported();
        }
        var current = await ReadEvent(calendar, Id(item), "id,type,seriesMasterId,originalStart", ct);
        return Text(current, "type") == Text(item, "type")
            && (Text(item, "seriesMasterId") is not { } parent || Text(current, "seriesMasterId") == parent)
            && Original(current) is { } original
            ? original : throw new CalendarChangeFailureException("calendar_unsupported",
                "Microsoft did not identify the original start of a recurring occurrence.");
    }

    private static string SlotDate(DateTimeOffset original, string zone) =>
        TimeZoneInfo.ConvertTime(original, CalendarAgenda.FindZone(zone) ?? throw Unsupported())
            .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool MatchesSlot(JsonElement item, string slot, string? zone)
    {
        if (True(item, "isCancelled"))
        {
            return false;
        }
        if (!IsDate(slot))
        {
            return Original(item) is { } original && Format(original) == slot;
        }
        if (zone is null)
        {
            throw Unsupported();
        }
        if (Text(item, "occurrenceId") is { Length: > 0 } occurrenceId)
        {
            return CancellationDate(occurrenceId) == slot;
        }
        if (Original(item) is { } instant)
        {
            return SlotDate(instant, zone) == slot;
        }
        var start = Value(item, "start");
        return Text(item, "type") == "occurrence" && Text(start, "timeZone") == zone
            && LocalTime(start).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) == slot;
    }

    private async Task<JsonElement> FindOccurrence(Calendar calendar, string masterId, string slot, string? zone, CancellationToken ct)
    {
        var byDate = IsDate(slot);
        if (!DateTimeOffset.TryParse(slot, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var center))
        {
            throw Unsupported();
        }
        var from = center.AddDays(-Math.Min(2, center.UtcDateTime.Date.Subtract(DateTime.MinValue).Days));
        var until = center.AddDays(Math.Min(2, DateTime.MaxValue.Date.Subtract(center.UtcDateTime.Date).Days));
        // Graph exposes /me/events/{id}/instances. The parent and the selected instance are read
        // separately through the selected-calendar endpoints before they may be modified.
        var instances = calendar.Graph.Client.Me.Events[Segment(masterId)].Instances.ToGetRequestInformation(config =>
        {
            config.QueryParameters.StartDateTime = Format(from);
            config.QueryParameters.EndDateTime = Format(until);
            config.QueryParameters.Top = 100;
            config.QueryParameters.Select = Select(SafetyFields);
        });
        var rows = await Pages(calendar, instances, byDate ? zone ?? throw Unsupported() : "UTC", EventLimit, ct);
        JsonElement match = default;
        foreach (var item in Unique(rows))
        {
            if (True(item, "isCancelled"))
            {
                continue;
            }
            if (Text(item, "seriesMasterId") != masterId || Text(item, "type") is not ("occurrence" or "exception"))
            {
                throw Unsupported();
            }
            var matches = !byDate && Original(item) is null
                ? Format(await ResolveOriginal(calendar, item, ct)) == slot : MatchesSlot(item, slot, zone);
            if (matches)
            {
                if (match.ValueKind != JsonValueKind.Undefined)
                {
                    throw Unsupported();
                }
                match = item;
            }
        }
        return match.ValueKind != JsonValueKind.Undefined ? match : throw Stale();
    }
}
