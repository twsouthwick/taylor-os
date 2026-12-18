using System.Text.Json;

namespace TayOs.Services;

internal sealed partial class GraphCalendarChanges
{
    private async Task<CalendarChangeSet> PreviewClear(Calendar target, DateTimeOffset from, DateTimeOffset until,
        CancellationToken ct)
    {
        var actions = new List<CalendarChange>();
        var masters = new Dictionary<string, bool>(StringComparer.Ordinal);
        var kept = 0;
        foreach (var row in Unique(await Pages(target, View(target, from, until), "UTC", ScanLimit, ct)))
        {
            var start = UtcTime(Value(row, "start"));
            if (start < from || start >= until)
            {
                continue;
            }
            var type = Text(row, "type");
            if (type == "seriesMaster" || !Appointment(row) || True(row, "isCancelled"))
            {
                kept++;
                continue;
            }
            var id = Id(row);
            string? master = null;
            string? slot = null;
            if (type is "occurrence" or "exception")
            {
                master = Text(row, "seriesMasterId") ?? throw Unsupported();
                if (!masters.TryGetValue(master, out var safe))
                {
                    var parent = await ReadEvent(target, master, SafetyFields, ct);
                    safe = Text(parent, "type") == "seriesMaster" && Appointment(parent) && !True(parent, "isCancelled");
                    masters.Add(master, safe);
                }
                if (!safe)
                {
                    kept++;
                    continue;
                }
                slot = Format(await ResolveOriginal(target, row, ct));
            }
            else if (type != "singleInstance" || Text(row, "seriesMasterId") is not null)
            {
                throw Unsupported();
            }
            if (actions.Count == EventLimit)
            {
                throw Limit();
            }
            actions.Add(new("clear:" + id, "Delete appointment", Title(row), When(row)
                + (slot is null ? "" : $" · original slot {slot}; the series remains."),
                id, ETag(row), MasterId: master, Slot: slot));
        }
        return new(target.Name, null, [.. actions],
            kept == 0 ? [] : [$"{kept} meeting, cancelled, or unverifiable event(s) will be kept."]);
    }

    private async Task<CalendarChangeSet> PreviewImport(Calendar source, Calendar target, DateTimeOffset from,
        DateTimeOffset until, bool removeMissing, CancellationToken ct)
    {
        // Canvas ownership tags hash the Graph /me id, which can differ from the OIDC subject stored on the grant.
        var account = Text(await Get(source.Grant, Root + "?$select=id", "UTC", ct), "id") is { Length: > 0 } graphId
            ? graphId : throw Unsupported();
        var key = Digest(account, source.Id);
        var sourceRows = Unique(await Pages(source, View(source, from, until), "UTC", ScanLimit, ct)).ToArray();
        if (sourceRows.Length > EventLimit)
        {
            throw Limit();
        }
        var paddedStart = from.Year == 1 && from.DayOfYear == 1 ? from : from.AddDays(-1);
        var paddedEnd = until.AddDays(1);
        var view = await Pages(target, View(target, paddedStart, paddedEnd, TagExpansion), "UTC", ScanLimit, ct);
        // Root events locate a previously imported standalone copy even if it was moved far outside the window.
        var targetRows = sourceRows.Length == 0 && !removeMissing ? [] : await Pages(target,
            target.Path + "/events?$top=100&" + Query(Fields, TagExpansion), "UTC", ScanLimit, ct);
        var rootIds = targetRows.Select(Id).ToHashSet(StringComparer.Ordinal);
        var indexed = Unique(targetRows.Concat(view.Where(row => !rootIds.Contains(Id(row)))))
            .Select(row => (Row: row, Tag: ReadTag(row)))
            .Where(value => value.Tag?.CalendarKey == key).ToArray();
        var taggedSingles = indexed.Where(x => x.Tag!.Version == "v1" && Text(x.Row, "type") == "singleInstance"
            && Text(x.Row, "seriesMasterId") is null).ToLookup(x => x.Tag!.EventKey, x => x.Row, StringComparer.Ordinal);
        var taggedSeries = indexed.Where(x => x.Tag!.Version == "v2" && Text(x.Row, "type") == "seriesMaster")
            .ToLookup(x => x.Tag!.EventKey, x => x.Row, StringComparer.Ordinal);
        var unowned = view.Where(row => ReadProperty(row, SourceProperty) is null && !True(row, "isCancelled")
            && Text(row, "type") != "seriesMaster").Select(Signature).ToHashSet(StringComparer.Ordinal);
        var selectionIds = view.Where(row => Intersects(row, from, until))
            .Select(Id).ToHashSet(StringComparer.Ordinal);
        var selectedMasters = view.Where(row => Text(row, "seriesMasterId") is not null && Intersects(row, from, until))
            .Select(row => Text(row, "seriesMasterId")!).ToHashSet(StringComparer.Ordinal);
        var actions = new List<CalendarChange>();
        var notes = new List<string>();
        var sourceKeys = new HashSet<string>(StringComparer.Ordinal);
        var activeMasters = new HashSet<string>(StringComparer.Ordinal);
        var groups = new SortedDictionary<string, List<JsonElement>>(StringComparer.Ordinal);
        var unchanged = 0;
        var matched = 0;
        var overlaps = 0;
        var retained = 0;

        foreach (var row in sourceRows)
        {
            var id = Id(row);
            var type = Text(row, "type");
            if (Value(row, "isCancelled").ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Unsupported();
            }
            if (type is "occurrence" or "exception" or "seriesMaster")
            {
                var master = type == "seriesMaster" ? id : Text(row, "seriesMasterId") ?? throw Unsupported();
                if (!groups.TryGetValue(master, out var members))
                {
                    groups.Add(master, members = []);
                }
                members.Add(row);
                continue;
            }
            if (type != "singleInstance" || Text(row, "seriesMasterId") is not null)
            {
                throw Unsupported();
            }
            if (True(row, "isCancelled"))
            {
                continue;
            }
            var eventKey = Digest(key, id);
            sourceKeys.Add(eventKey);
            var fields = await CopyFields(source, row, ct);
            var tag = $"v1:{key}:{eventKey}:{Digest(fields)}";
            var candidates = taggedSingles[eventKey].ToArray();
            if (candidates.Length > 1)
            {
                throw new JobFailedException("calendar_duplicate",
                    "Multiple Outlook appointments claim the same standalone source. Resolve the duplicate copies in Outlook and preview again.");
            }
            if (candidates.SingleOrDefault() is { ValueKind: JsonValueKind.Object } existing)
            {
                var prior = ReadTag(existing)!.Value;
                if (prior == tag)
                {
                    unchanged++;
                    continue;
                }
                VerifyTarget(existing, Id(existing), "singleInstance", prior);
                actions.Add(new("single:" + eventKey, "Update", Title(fields),
                    $"Before: {Title(existing)}, {AppointmentDetails(existing)}. After: {AppointmentDetails(fields)}.",
                    Id(existing), ETag(existing), Body(fields, tag, id), ExpectedTag: prior));
            }
            else if (unowned.Contains(Signature(fields)))
            {
                matched++;
            }
            else
            {
                actions.Add(new("single:" + eventKey, "Add", Title(fields), AppointmentDetails(fields),
                    Body: Body(fields, tag, id, transactionId: Digest(target.Id, tag))));
            }
        }

        foreach (var (id, rows) in groups)
        {
            var eventKey = Digest(key, id);
            foreach (var item in rows)
            {
                sourceKeys.Add(Digest(key, Id(item)));
            }
            if (rows.All(row => True(row, "isCancelled")))
            {
                continue;
            }
            var sourceState = await ReadMaster(source, id, ct);
            if (True(sourceState.Master, "isCancelled"))
            {
                continue;
            }
            var desired = await ReadSeries(source, sourceState, ct);
            activeMasters.Add(eventKey);
            var exceptionIds = desired.Edits.Select(edit => edit.Id).ToHashSet(StringComparer.Ordinal);
            if (rows.Any(row => (Text(row, "type") == "exception" && !True(row, "isCancelled") && !exceptionIds.Contains(Id(row)))
                || (Text(row, "type") is "occurrence" or "exception" && True(row, "isCancelled")
                    && !desired.Cancelled.Contains(CancellationDate(Text(row, "occurrenceId")), StringComparer.Ordinal))))
            {
                throw Unsupported();
            }
            var occurrenceKeys = rows.Where(row => Id(row) != id).Select(Id).Concat(exceptionIds)
                .Select(occurrenceId => Digest(key, occurrenceId)).ToHashSet(StringComparer.Ordinal);
            sourceKeys.UnionWith(occurrenceKeys);
            var candidates = taggedSeries[eventKey].ToArray();
            if (candidates.Length == 0 && rows.Any(row => !True(row, "isCancelled") && unowned.Contains(Signature(row))))
            {
                overlaps++;
            }
            // A standalone appointment later made recurring keeps its ID as the series master.
            sourceKeys.Add(eventKey);
            var legacy = occurrenceKeys.Append(eventKey).Order(StringComparer.Ordinal).SelectMany(k => taggedSingles[k])
                .Where(row => selectionIds.Contains(Id(row)) && Appointment(row)).ToArray();
            var count = actions.Count;
            await PlanSeries(target, id, key, eventKey, desired, candidates, actions, ct);
            foreach (var row in legacy)
            {
                actions.Add(SingleRemoval(row, "Replace earlier standalone copy"));
            }
            if (actions.Count == count)
            {
                unchanged++;
            }
        }

        if (removeMissing)
        {
            var singles = taggedSingles.Where(group => !sourceKeys.Contains(group.Key))
                .SelectMany(group => group).Where(row => selectionIds.Contains(Id(row)) && Appointment(row)).ToArray();
            var series = taggedSeries.Where(group => !activeMasters.Contains(group.Key)
                && group.Any(row => selectedMasters.Contains(Id(row)))).ToArray();
            if (singles.Length != 0 || series.Length != 0)
            {
                var roots = Unique(await Pages(source, source.Path + "/events?$top=100&" + Query("id,type,isCancelled"),
                    "UTC", ScanLimit, ct)).ToArray();
                if (roots.Any(row => Text(row, "type") is not ("singleInstance" or "seriesMaster")
                    || Value(row, "isCancelled").ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                {
                    throw Unsupported();
                }
                var live = roots.Where(row => !True(row, "isCancelled"))
                    .Select(row => (Key: Digest(key, Id(row)), Master: Text(row, "type") == "seriesMaster")).ToArray();
                var liveKeys = live.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
                var hasLiveSeries = live.Any(x => x.Master);
                foreach (var row in singles)
                {
                    var ownership = ReadTag(row)!;
                    if (liveKeys.Contains(ownership.EventKey))
                    {
                        continue;
                    }
                    if (hasLiveSeries && !await VerifiedMissingSingle(source, target, row, ownership, ct))
                    {
                        retained++;
                        continue;
                    }
                    actions.Add(SingleRemoval(row, "Remove missing copy"));
                }
                foreach (var group in series.Where(group => !liveKeys.Contains(group.Key)).OrderBy(group => group.Key, StringComparer.Ordinal))
                {
                    foreach (var row in group)
                    {
                        var state = await ReadMaster(target, Id(row), ct);
                        actions.Add(await SeriesRemoval(target, state, ReadTag(row)!.Value, "Remove missing series", ct));
                    }
                }
            }
        }
        if (unchanged != 0) notes.Add($"{unchanged} app-owned event(s) or series already match.");
        if (matched != 0) notes.Add($"{matched} standalone event(s) match an untagged destination event and will be left alone.");
        if (overlaps != 0) notes.Add($"{overlaps} series may overlap untagged destination events. Those events will be left alone.");
        if (retained != 0) notes.Add($"{retained} older standalone copy/copies were kept because their source could not be verified.");
        return new(target.Name, source.Name, [.. actions], [.. notes]);
    }

    private async Task<bool> VerifiedMissingSingle(Calendar source, Calendar destination, JsonElement row, Ownership ownership,
        CancellationToken ct)
    {
        // Canvas tags are one-way hashes. A legacy row could have come from an occurrence of a
        // still-live series; a complete root scan alone does not prove that occurrence is gone.
        const string sourceIdExpand = $"singleValueExtendedProperties($filter=id eq '{SourceIdProperty}')";
        var copy = await ReadEvent(destination, Id(row), SafetyFields, ct, expand: sourceIdExpand);
        var sourceId = ReadProperty(copy, SourceIdProperty);
        if (string.IsNullOrEmpty(sourceId) || Digest(ownership.CalendarKey, sourceId) != ownership.EventKey)
        {
            return false;
        }
        using var message = CreateRequest(source.Grant, HttpMethod.Get, new Uri(source.Path + "/events/" + Segment(sourceId)
            + "?" + Query("id,type,isCancelled")), "UTC");
        using var response = await client.SendAsync(message, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return true;
        }
        EnsureSuccess(response, write: false);
        var current = await ReadJson(response, ct);
        return Id(current) == sourceId && Text(current, "type") == "singleInstance" && True(current, "isCancelled");
    }

    private static bool Intersects(JsonElement row, DateTimeOffset from, DateTimeOffset until)
    {
        var start = UtcTime(Value(row, "start"));
        return start < until && (start >= from || UtcTime(Value(row, "end")) > from);
    }

    private static IEnumerable<JsonElement> Unique(IEnumerable<JsonElement> rows) =>
        rows.GroupBy(Id, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var row = group.First();
                // A changing collection can repeat an ID at a page boundary. Only an identical
                // version and snapshot may be used to deduplicate it.
                if (group.Skip(1).Any(other => !JsonElement.DeepEquals(row, other)))
                {
                    throw Stale();
                }
                return row;
            });

    private static CalendarChange SingleRemoval(JsonElement row, string label)
    {
        var tag = ReadTag(row)?.Value ?? throw Stale();
        var id = Id(row);
        VerifyTarget(row, id, "singleInstance", tag);
        return new("retire-single:" + id, label, Title(row), When(row), id, ETag(row), ExpectedTag: tag);
    }

    private async Task<CalendarChange> SeriesRemoval(Calendar calendar, SeriesState state, string tag, string label,
        CancellationToken ct)
    {
        VerifyMaster(state, tag);
        var series = await ReadSeries(calendar, state, ct);
        var id = Id(state.Master);
        var exceptions = series.Edits.Select(edit => $"Edited {edit.Slot} to {Title(edit.Fields)}, {AppointmentDetails(edit.Fields)}")
            .Concat(series.Cancelled.Select(date => $"Cancelled original local slot {date}"));
        return new("retire-series:" + id, label, Title(series.Fields),
            string.Join(" ", new[] { SeriesWhen(series.Fields, series.Recurrence) }.Concat(exceptions)),
            id, ETag(state.Master), ExpectedTag: tag, Series: true);
    }

    private async Task PlanSeries(Calendar target, string sourceId, string key, string eventKey, SeriesContent desired,
        JsonElement[] candidates, List<CalendarChange> actions, CancellationToken ct)
    {
        var version = Digest(Comparable(desired.Fields), desired.Recurrence);
        var tag = $"v2:{key}:{eventKey}:{version}";
        var details = SeriesWhen(desired.Fields, desired.Recurrence);
        var zone = Text(Value(desired.Recurrence, "range"), "recurrenceTimeZone")!;
        var seriesKey = "series:" + eventKey;
        SeriesState? resume = null;
        SeriesContent? current = null;
        var states = new Dictionary<string, SeriesState>(StringComparer.Ordinal);
        var edits = desired.Edits.ToDictionary(edit => edit.Slot, StringComparer.Ordinal);
        foreach (var candidate in candidates.Where(row => ReadTag(row)?.Value == tag))
        {
            var id = Id(candidate);
            var state = await ReadMaster(target, id, ct);
            states.Add(id, state);
            var data = await ReadSeries(target, state, ct);
            if (!True(state.Master, "isCancelled") && ReadTag(state.Master)?.Value == tag
                && Digest(Comparable(data.Fields), data.Recurrence) == version
                && data.Cancelled.All(date => desired.Cancelled.Contains(date, StringComparer.Ordinal))
                && data.Edits.All(edit => edits.ContainsKey(edit.Slot)))
            {
                resume = state;
                current = data;
                break;
            }
        }
        if (resume is null && candidates.Length == 1 && desired.Edits.Length == 0 && desired.Cancelled.Length == 0)
        {
            var row = candidates[0];
            var id = Id(row);
            var state = states.TryGetValue(id, out var read) ? read : await ReadMaster(target, id, ct);
            states[id] = state;
            if (!True(state.Master, "isCancelled") && state.Exceptions.Length == 0 && state.Cancelled.Length == 0)
            {
                var previousTag = ReadTag(row)!.Value;
                VerifyMaster(state, previousTag);
                var previous = await ReadSeries(target, state, ct);
                actions.Add(new(seriesKey, "Update series", Title(desired.Fields),
                    $"Before: {Title(previous.Fields)}, {SeriesWhen(previous.Fields, previous.Recurrence)} After: {details}",
                    id, ETag(state.Master), Body(desired.Fields, tag, sourceId, desired.Recurrence),
                    ExpectedTag: previousTag, Series: true));
                return;
            }
        }

        var existingId = resume is null ? null : Id(resume.Master);
        if (existingId is null)
        {
            var previous = candidates.Where(row => ReadTag(row)?.Value == tag).Select(Id).FirstOrDefault()
                ?? candidates.Select(Id).FirstOrDefault();
            var revision = Digest(tag, desired.Edits.Select(edit => new object[] { edit.Slot, Comparable(edit.Fields) }).ToArray(),
                desired.Cancelled);
            actions.Add(new(seriesKey, "Add series", Title(desired.Fields), details,
                Body: Body(desired.Fields, tag, sourceId, desired.Recurrence, Digest(target.Id, revision, previous)), Series: true));
        }
        var currentEdits = current?.Edits.ToDictionary(edit => edit.Slot, StringComparer.Ordinal) ?? [];
        foreach (var desiredEdit in desired.Edits)
        {
            if (currentEdits.TryGetValue(desiredEdit.Slot, out var existing)
                && Digest(Comparable(existing.Fields)) == Digest(Comparable(desiredEdit.Fields)))
            {
                continue;
            }
            var occurrence = default(JsonElement);
            if (resume is not null)
            {
                VerifyTarget(resume.Master, existingId!, "seriesMaster", tag);
                occurrence = existing is not null
                    ? resume.Exceptions.Single(row => Id(row) == existing.Id)
                    : await FindOccurrence(target, existingId!, desiredEdit.Slot, zone, ct);
                if (!Appointment(occurrence))
                {
                    throw Stale();
                }
            }
            actions.Add(new($"edit:{eventKey}:{desiredEdit.Slot}", "Edit occurrence", Title(desiredEdit.Fields),
                $"Original slot {desiredEdit.Slot}; now {AppointmentDetails(desiredEdit.Fields)}. Series: {details}",
                occurrence.ValueKind == JsonValueKind.Undefined ? null : Id(occurrence),
                occurrence.ValueKind == JsonValueKind.Undefined ? null : ETag(occurrence),
                desiredEdit.Fields, existingId is null ? seriesKey : null, existingId, desiredEdit.Slot, zone, tag));
        }
        foreach (var date in desired.Cancelled)
        {
            if (current?.Cancelled.Contains(date, StringComparer.Ordinal) == true)
            {
                continue;
            }
            var occurrence = default(JsonElement);
            if (resume is not null)
            {
                VerifyTarget(resume.Master, existingId!, "seriesMaster", tag);
                occurrence = await FindOccurrence(target, existingId!, date, zone, ct);
                if (!Appointment(occurrence))
                {
                    throw Stale();
                }
            }
            var when = occurrence.ValueKind == JsonValueKind.Undefined ? "" : $" · {When(occurrence)}";
            actions.Add(new($"cancel:{eventKey}:{date}", "Cancel occurrence", Title(desired.Fields),
                $"Original local slot {date} ({zone}){when}. Series: {details}",
                occurrence.ValueKind == JsonValueKind.Undefined ? null : Id(occurrence),
                occurrence.ValueKind == JsonValueKind.Undefined ? null : ETag(occurrence),
                MasterKey: existingId is null ? seriesKey : null, MasterId: existingId, Slot: date, Zone: zone, ExpectedTag: tag));
        }
        foreach (var row in candidates.Where(row => Id(row) != existingId))
        {
            var id = Id(row);
            var state = states.TryGetValue(id, out var read) ? read : await ReadMaster(target, id, ct);
            actions.Add(await SeriesRemoval(target, state, ReadTag(row)!.Value, "Remove earlier series", ct));
        }
    }
}
