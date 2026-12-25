using System.Text;
using TayOs.Calendar;

namespace TayOs.Provider.ICalendar;

/// <summary>Bounded loading of untrusted iCalendar text, shared by the iCalendar providers.</summary>
internal static class ICalendarText
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal static string Decode(byte[] body)
    {
        try
        {
            return Utf8.GetString(body).TrimStart('\uFEFF');
        }
        catch (ArgumentException)
        {
            throw Unreadable("parse");
        }
    }

    /// <summary>Loads one complete VCALENDAR 2.0 object. Call it and expand its events inside <see cref="Guard{T}"/>.</summary>
    internal static Ical.Net.Calendar Load(string text, CancellationToken ct)
    {
        CheckEnvelope(text, ct);
        var calendar = Ical.Net.Calendar.Load(text) ?? throw Unreadable("parse");
        return calendar.Version == "2.0" ? calendar : throw Unreadable("parse");
    }

    /// <summary>Runs parsing or expansion, replacing library exceptions, which can include calendar contents.</summary>
    internal static T Guard<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException
            or OverflowException or Ical.Net.Evaluation.EvaluationException or TimeZoneNotFoundException
            or System.Runtime.Serialization.SerializationException or NodaTime.TimeZones.DateTimeZoneNotFoundException)
        {
            // Never keep them as inner exceptions.
            throw Unreadable("parse or expansion");
        }
    }

    private static void CheckEnvelope(string text, CancellationToken ct)
    {
        // The library tolerates partial input; never replace a saved agenda with a truncated calendar.
        using var lines = new StringReader(text);
        var scopes = new Stack<string>();
        var complete = false;
        var unfoldedLength = 0;
        while (lines.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (line.Length == 0)
                continue;
            unfoldedLength = line[0] is ' ' or '\t' ? unfoldedLength + line.Length : line.Length;
            if (unfoldedLength > 64 * 1024)
                throw Unreadable("line limit");
            if (complete || scopes.Count == 0 && !line.Equals("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
                throw Unreadable("parse");
            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase))
            {
                if (scopes.Count >= 8)
                    throw Unreadable("parse");
                scopes.Push(line[6..]);
            }
            else if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
            {
                if (!scopes.TryPop(out var scope) || !line.AsSpan(4).Equals(scope, StringComparison.OrdinalIgnoreCase))
                    throw Unreadable("parse");
                complete = scopes.Count == 0;
            }
        }
        if (!complete)
            throw Unreadable("parse");
    }

    internal static CalendarPayloadException Unreadable(string stage) => new(stage, "VCALENDAR");
}
