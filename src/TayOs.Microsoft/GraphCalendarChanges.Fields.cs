using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TayOs.Providers.Microsoft;

internal sealed partial class GraphCalendarChanges
{
    private static readonly string[] Weekdays = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];

    private sealed record Ownership(string Version, string CalendarKey, string EventKey, string Value);

    private static Ownership? ReadTag(JsonElement item)
    {
        var value = ReadProperty(item, SourceProperty);
        if (value is null || !OwnershipPattern().IsMatch(value))
        {
            return null;
        }
        var parts = value.Split(':');
        return new(parts[0], parts[1], parts[2], value);
    }

    private static string? ReadProperty(JsonElement item, string property)
    {
        var values = Value(item, "singleValueExtendedProperties");
        if (values.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }
        if (values.ValueKind != JsonValueKind.Array)
        {
            throw Unsupported();
        }
        var found = values.EnumerateArray().Where(row =>
            string.Equals(Text(row, "id"), property, StringComparison.OrdinalIgnoreCase)).ToArray();
        return found.Length switch
        {
            0 => null,
            1 => Text(found[0], "value") ?? throw Unsupported(),
            _ => throw Unsupported(),
        };
    }

    [GeneratedRegex(@"\Av[12]:[A-Za-z0-9_-]+:[A-Za-z0-9_-]+:[A-Za-z0-9_-]+\z")]
    private static partial Regex OwnershipPattern();

    [GeneratedRegex(@"\AOID\.[^.]+\.(\d{4}-\d{2}-\d{2})\z")]
    private static partial Regex CancellationPattern();

    [GeneratedRegex(@"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?\z")]
    private static partial Regex LocalTimestampPattern();

    [GeneratedRegex(@"(?:Z|[+-]\d{2}:\d{2})\z")]
    private static partial Regex OffsetPattern();

    private static string Digest(params object?[] parts)
    {
        var json = new StringBuilder();
        AppendCanvasJson(JsonSerializer.SerializeToElement(parts), json);
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(json.ToString())))[..32]
            .Replace('+', '-').Replace('/', '_');
    }

    // Match JSON.stringify, including non-ASCII subjects, to keep existing canvas ownership digests.
    private static void AppendCanvasJson(JsonElement value, StringBuilder output)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                output.Append('{');
                var comma = false;
                foreach (var property in value.EnumerateObject())
                {
                    if (comma) output.Append(',');
                    comma = true;
                    AppendCanvasString(property.Name, output);
                    output.Append(':');
                    AppendCanvasJson(property.Value, output);
                }
                output.Append('}');
                break;
            case JsonValueKind.Array:
                output.Append('[');
                comma = false;
                foreach (var element in value.EnumerateArray())
                {
                    if (comma) output.Append(',');
                    comma = true;
                    AppendCanvasJson(element, output);
                }
                output.Append(']');
                break;
            case JsonValueKind.String:
                AppendCanvasString(value.GetString()!, output);
                break;
            default:
                output.Append(value.GetRawText());
                break;
        }
    }

    private static void AppendCanvasString(string value, StringBuilder output)
    {
        output.Append('"');
        foreach (var c in value)
        {
            output.Append(c switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\b' => "\\b", '\f' => "\\f",
                '\n' => "\\n", '\r' => "\\r", '\t' => "\\t",
                < ' ' => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture), _ => c.ToString(),
            });
        }
        output.Append('"');
    }

    private static void ValidateZone(string zone)
    {
        if (string.IsNullOrWhiteSpace(zone) || zone.Length > 128 || zone == "tzone://Microsoft/Custom"
            || zone.Any(c => c is < ' ' or > '~' or '"' or '\\'))
        {
            throw Unsupported();
        }
    }

    private static string Title(JsonElement item) =>
        Text(item, "subject") is { Length: > 0 } title ? title : "(No title)";

    private static bool IsDate(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    private static string CancellationDate(string? raw) =>
        raw is not null && CancellationPattern().Match(raw) is { Success: true } match && IsDate(match.Groups[1].Value)
            ? match.Groups[1].Value : throw Unsupported();

    private static DateTimeOffset? Original(JsonElement item) =>
        Text(item, "originalStart") is { } raw && OffsetPattern().IsMatch(raw)
        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
            ? value.ToUniversalTime() : null;

    private static DateTime LocalTime(JsonElement value) =>
        Text(value, "dateTime") is { } raw && LocalTimestampPattern().IsMatch(raw)
        && DateTime.TryParseExact(raw, ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : throw Unsupported();

    private static DateTimeOffset UtcTime(JsonElement value) =>
        Text(value, "timeZone") is "UTC" ? new(LocalTime(value), TimeSpan.Zero) : throw Unsupported();

    private static string Signature(JsonElement item) =>
        Digest(Title(item), Format(UtcTime(Value(item, "start"))), Format(UtcTime(Value(item, "end"))), True(item, "isAllDay"));

    private async Task<JsonElement> CopyFields(Calendar calendar, JsonElement item, CancellationToken ct, string? seriesZone = null)
    {
        var allDay = True(item, "isAllDay");
        var zone = seriesZone ?? (allDay ? Text(item, "originalStartTimeZone") ?? throw Unsupported() : "UTC");
        ValidateZone(zone);
        var local = zone == "UTC" ? item : await ReadEvent(calendar, Id(item), "id,start,end", ct, zone);
        var start = Value(local, "start");
        var end = Value(local, "end");
        var startTime = LocalTime(start);
        var endTime = LocalTime(end);
        if (endTime < startTime || (allDay && (startTime.TimeOfDay != TimeSpan.Zero
            || endTime.TimeOfDay != TimeSpan.Zero || startTime == endTime))
            || ((!allDay || seriesZone is not null)
                && (Text(start, "timeZone") != zone || Text(end, "timeZone") != zone)))
        {
            throw Unsupported();
        }
        var exportZone = seriesZone ?? "UTC";
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["subject"] = Title(item),
            ["start"] = new { dateTime = Text(start, "dateTime"), timeZone = exportZone },
            ["end"] = new { dateTime = Text(end, "dateTime"), timeZone = exportZone },
            ["isAllDay"] = allDay,
            ["location"] = new { displayName = Text(Value(item, "location"), "displayName") ?? "" },
        };
        foreach (var name in new[] { "showAs", "sensitivity" })
        {
            var property = Value(item, name);
            if (property.ValueKind is JsonValueKind.String or JsonValueKind.Null)
            {
                fields[name] = property;
            }
        }
        return JsonSerializer.SerializeToElement(fields);
    }

    private static JsonElement Comparable(JsonElement fields)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in fields.EnumerateObject())
        {
            result[property.Name] = property.Name is "start" or "end"
                ? new[] { LocalTime(property.Value).ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
                    Text(property.Value, "timeZone") }
                : property.Value;
        }
        return JsonSerializer.SerializeToElement(result);
    }

    private static JsonElement Recurrence(JsonElement item, string zone)
    {
        var recurrence = Value(item, "recurrence");
        var pattern = Value(recurrence, "pattern");
        var type = Text(pattern, "type");
        var rule = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = type,
            ["interval"] = Positive(pattern, "interval"),
        };
        switch (type)
        {
            case "relativeYearly" or "absoluteYearly":
                rule["month"] = Positive(pattern, "month", 12);
                break;
            case "daily" or "weekly" or "relativeMonthly" or "absoluteMonthly":
                break;
            default:
                throw Unsupported();
        }
        if (type is "absoluteMonthly" or "absoluteYearly")
        {
            rule["dayOfMonth"] = Positive(pattern, "dayOfMonth", 31);
        }
        if (type is "weekly" or "relativeYearly" or "relativeMonthly")
        {
            var days = Value(pattern, "daysOfWeek");
            if (days.ValueKind != JsonValueKind.Array)
            {
                throw Unsupported();
            }
            var names = days.EnumerateArray().Select(day => day.ValueKind == JsonValueKind.String
                ? day.GetString() : null).Order(StringComparer.Ordinal).ToArray();
            if (names.Length is < 1 or > 7 || names.Distinct(StringComparer.Ordinal).Count() != names.Length
                || names.Any(day => !Weekdays.Contains(day, StringComparer.Ordinal)))
            {
                throw Unsupported();
            }
            rule["daysOfWeek"] = names;
            if (type == "weekly")
            {
                var first = Text(pattern, "firstDayOfWeek") ?? "sunday";
                rule["firstDayOfWeek"] = Weekdays.Contains(first, StringComparer.Ordinal) ? first : throw Unsupported();
            }
            else
            {
                var index = Text(pattern, "index") ?? "first";
                rule["index"] = index is "first" or "second" or "third" or "fourth" or "last" ? index : throw Unsupported();
            }
        }
        var range = Value(recurrence, "range");
        var start = Text(range, "startDate");
        if (start is null || !IsDate(start))
        {
            throw Unsupported();
        }
        var timeZone = Text(range, "recurrenceTimeZone");
        timeZone = string.IsNullOrEmpty(timeZone) ? zone : timeZone;
        ValidateZone(timeZone);
        // Slot-to-date matching must have a known local zone; unsupported Graph-only custom zones fail closed.
        _ = CalendarAgenda.FindZone(timeZone) ?? throw Unsupported();
        var bounds = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["type"] = Text(range, "type"),
            ["startDate"] = start,
            ["recurrenceTimeZone"] = timeZone,
        };
        switch (Text(range, "type"))
        {
            case "endDate":
                var end = Text(range, "endDate");
                bounds["endDate"] = end is not null && IsDate(end) && string.CompareOrdinal(end, start) >= 0
                    ? end : throw Unsupported();
                break;
            case "numbered":
                bounds["numberOfOccurrences"] = Positive(range, "numberOfOccurrences");
                break;
            case "noEnd":
                break;
            default:
                throw Unsupported();
        }
        return JsonSerializer.SerializeToElement(new { pattern = rule, range = bounds });
    }

    private static int Positive(JsonElement item, string name, int max = int.MaxValue) =>
        Value(item, name) is { ValueKind: JsonValueKind.Number } value
        && value.TryGetInt32(out var count) && count > 0 && count <= max ? count : throw Unsupported();

    private static JsonElement Body(JsonElement fields, string tag, string sourceId,
        JsonElement? recurrence = null, string? transactionId = null)
    {
        var body = fields.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal);
        if (recurrence is { } pattern)
        {
            body["recurrence"] = pattern;
        }
        if (transactionId is not null)
        {
            body["isReminderOn"] = false;
            body["transactionId"] = transactionId;
        }
        body["singleValueExtendedProperties"] = new[]
        {
            new { id = SourceProperty, value = tag },
            new { id = SourceIdProperty, value = sourceId },
        };
        return JsonSerializer.SerializeToElement(body);
    }

    private static void ValidateWriteBody(JsonElement body, bool create, bool series, bool occurrence)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw Stale();
        }
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in body.EnumerateObject())
        {
            if (!names.Add(field.Name) || !(field.Name switch
            {
                "subject" or "showAs" or "sensitivity" => field.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null,
                "isAllDay" => field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "start" or "end" => StringObject(field.Value, ["dateTime", "timeZone"]),
                "location" => StringObject(field.Value, ["displayName"]),
                "recurrence" => series && SafeRecurrence(field.Value),
                "transactionId" => create && field.Value.ValueKind == JsonValueKind.String,
                "isReminderOn" => create && field.Value.ValueKind == JsonValueKind.False,
                "singleValueExtendedProperties" => !occurrence && ValidProperties(field.Value),
                _ => false,
            }))
            {
                throw Stale();
            }
        }
        if ((series != names.Contains("recurrence")) || (create != names.Contains("transactionId"))
            || (!occurrence != names.Contains("singleValueExtendedProperties")))
        {
            throw Stale();
        }
    }

    private static bool StringObject(JsonElement item, string[] names) =>
        item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == names.Length
        && names.All(n => Text(item, n) is not null);

    private static bool SafeRecurrence(JsonElement item) =>
        item.ValueKind == JsonValueKind.Object && item.EnumerateObject().Count() == 2
        && ScalarObject(Value(item, "pattern"), ["type", "interval", "month", "dayOfMonth", "daysOfWeek", "firstDayOfWeek", "index"])
        && ScalarObject(Value(item, "range"), ["type", "startDate", "endDate", "recurrenceTimeZone", "numberOfOccurrences"]);

    private static bool ScalarObject(JsonElement item, string[] names) =>
        item.ValueKind == JsonValueKind.Object
        && item.EnumerateObject().All(p => names.Contains(p.Name, StringComparer.Ordinal)
            && (p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number
                || (p.Name == "daysOfWeek" && p.Value.ValueKind == JsonValueKind.Array
                    && p.Value.EnumerateArray().All(day => day.ValueKind == JsonValueKind.String))));

    private static bool ValidProperties(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2
        && StringObject(value[0], ["id", "value"]) && Text(value[0], "id") == SourceProperty
        && OwnershipPattern().IsMatch(Text(value[0], "value")!)
        && StringObject(value[1], ["id", "value"]) && Text(value[1], "id") == SourceIdProperty;

    private static string When(JsonElement fields)
    {
        var start = Value(fields, "start");
        var end = Value(fields, "end");
        return $"{Text(start, "dateTime")} → {Text(end, "dateTime")} ({Text(start, "timeZone")})"
            + (True(fields, "isAllDay") ? " · all-day, end date exclusive" : "");
    }

    private static string AppointmentDetails(JsonElement fields)
    {
        var location = Text(Value(fields, "location"), "displayName");
        var availability = Text(fields, "showAs");
        var visibility = Text(fields, "sensitivity");
        return When(fields)
            + (string.IsNullOrEmpty(location) ? "" : $" · location: {location}")
            + (availability is null ? "" : $" · availability: {availability}")
            + (visibility is null ? "" : $" · visibility: {visibility}");
    }

    private static string SeriesWhen(JsonElement fields, JsonElement recurrence)
    {
        var pattern = Value(recurrence, "pattern");
        var range = Value(recurrence, "range");
        var bounds = Text(range, "type") switch
        {
            "endDate" => $"through {Text(range, "endDate")}",
            "numbered" => $"for {Positive(range, "numberOfOccurrences")} occurrences",
            _ => "no end date",
        };
        var qualifiers = string.Join(", ", pattern.EnumerateObject().Where(p => p.Name is not ("type" or "interval"))
            .Select(p => $"{p.Name}: {p.Value}"));
        return $"{AppointmentDetails(fields)} · {Text(pattern, "type")} (interval {Positive(pattern, "interval")})"
            + (qualifiers.Length > 0 ? $" · {qualifiers}" : "")
            + $" · starts {Text(range, "startDate")}, {bounds} ({Text(range, "recurrenceTimeZone")}); may affect dates outside the preview range.";
    }
}
