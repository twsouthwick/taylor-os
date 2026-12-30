using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Provider.Microsoft.Tests;

[Trait("Category", "Unit")]
public sealed class GraphCalendarChangesTests
{
    private static readonly CalendarSelection Destination = new("destination", "dest");
    private static readonly CalendarSelection Source = new("source", "src");
    private static readonly DateOnly From = new(2026, 3, 8);
    private static readonly CalendarChangeRequest Clear = new(Destination, From, From.AddDays(1));
    private static readonly CalendarChangeRequest Import = Clear with { Source = Source };
    private const string Tag = "String {6d3f2a8e-5b7c-4e19-9a42-1c8b7e0f3d55} Name CalendarUtilitiesSource";
    private const string Time = "2026-03-08T09:00:00";

    [Fact]
    public async Task ACalendarClearPlansOnlyAppointmentsThatStartInRange()
    {
        // Arrange
        var active = Event("active", Time);
        var meeting = Event("meeting", Time);
        meeting["attendees"] = new JsonArray(new JsonObject());
        var series = Event("master", Time, "seriesMaster");
        var end = Event("end", "2026-03-09T00:00:00");
        var spanning = Event("spanning", "2026-03-07T23:30:00");
        spanning["end"] = At("2026-03-08T00:30:00");
        using var calendar = Calendars(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1.0/me/calendars/dest" => Calendar("dest", true),
            "/v1.0/me/calendars/dest/calendarView" => Page(meeting, end, active, spanning, series),
            _ => throw new InvalidOperationException("Unexpected fake request."),
        });

        // Act
        var plan = await calendar.Destination.PreviewAsync(Clear, null, default);

        // Assert
        var change = Assert.Single(plan.Actions);
        Assert.Equal("active", change.EventId);
        Assert.DoesNotContain("master", change.Key);
        Assert.Contains(Time, change.Details);
    }

    [Fact]
    public async Task ACalendarClearHoldsTheGuardThroughTheConditionalDelete()
    {
        // Arrange
        var active = Event("active", Time);
        var guardOpen = false;
        var deletes = new List<(HttpMethod Method, string[] IfMatch, bool GuardOpen)>();
        CancellationToken? guardToken = null;
        using var stop = new CancellationTokenSource();
        using var calendar = Calendars(request =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v1.0/me/calendars/dest": return Calendar("dest", true);
                case "/v1.0/me/calendars/dest/calendarView": return Page(active);
                case "/v1.0/me/calendars/dest/events/active" when request.Method == HttpMethod.Get: return active;
                case "/v1.0/me/calendars/dest/events/active":
                    deletes.Add((request.Method, request.Headers.IfMatch.Select(tag => tag.ToString()).ToArray(), guardOpen));
                    stop.Cancel();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                default: throw new InvalidOperationException("Unexpected fake request.");
            }
        });
        var change = (await calendar.Destination.PreviewAsync(Clear, null, default)).Actions.Single();

        // Act
        var id = await calendar.Destination.ApplyAsync(Destination, change, new Dictionary<string, string>(), token =>
        {
            guardToken = token;
            guardOpen = true;
            return Task.FromResult<IAsyncDisposable>(new Scope(() => guardOpen = false));
        }, stop.Token);

        // Assert
        Assert.Null(id);
        Assert.Equal(stop.Token, guardToken);
        var delete = Assert.Single(deletes);
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Equal("W/\"version\"", Assert.Single(delete.IfMatch));
        Assert.True(delete.GuardOpen);
        Assert.False(guardOpen);
    }

    [Fact]
    public async Task SendsPreviewQueriesThroughTheSdkWithTheExistingFieldsBoundsAndPreferences()
    {
        // Arrange
        var queries = new List<string>();
        var preferences = new List<string>();
        using var calendar = Calendars(request =>
        {
            preferences.Add(string.Join(", ", request.Headers.GetValues("Prefer")));
            queries.Add(Uri.UnescapeDataString(request.RequestUri!.PathAndQuery));
            return request.RequestUri.AbsolutePath == "/v1.0/me/calendars/dest" ? Calendar("dest", true) : Page();
        });

        // Act
        await calendar.Destination.PreviewAsync(Clear, null, default);

        // Assert
        Assert.All(preferences, preference => Assert.Equal("outlook.timezone=\"UTC\", IdType=\"ImmutableId\"", preference));
        Assert.Equal("/v1.0/me/calendars/dest?$select=id,name,canEdit", queries[0]);
        var view = queries[1];
        Assert.StartsWith("/v1.0/me/calendars/dest/calendarView?", view);
        Assert.Contains("startDateTime=2026-03-08T00:00:00Z", view);
        Assert.Contains("endDateTime=2026-03-09T00:00:00Z", view);
        Assert.Contains("$top=100", view);
        Assert.Contains("$select=id,type,subject,start,end,isAllDay,isCancelled,originalStartTimeZone,location,showAs,"
            + "sensitivity,attendees,isOrganizer,changeKey,seriesMasterId,originalStart,occurrenceId,recurrence", view);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, CalendarChangeFailureKind.ReconnectRequired, "reconnect")]
    [InlineData(HttpStatusCode.Accepted, CalendarChangeFailureKind.OutcomeUnconfirmed, "calendar_write_unconfirmed")]
    public async Task AnUnconfirmedOrClaimsChallengedDeleteIsNotSentAgain(
        HttpStatusCode status, CalendarChangeFailureKind kind, string code)
    {
        // Arrange
        var active = Event("active", Time);
        var deletes = 0;
        using var calendar = Calendars(request =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v1.0/me/calendars/dest": return Calendar("dest", true);
                case "/v1.0/me/calendars/dest/calendarView": return Page(active);
                case "/v1.0/me/calendars/dest/events/active" when request.Method == HttpMethod.Get: return active;
                case "/v1.0/me/calendars/dest/events/active":
                    deletes++;
                    var response = new HttpResponseMessage(status);
                    if (status == HttpStatusCode.Unauthorized)
                    {
                        response.Headers.WwwAuthenticate.ParseAdd(
                            "Bearer realm=\"\", error=\"insufficient_claims\", claims=\"eyJhY2Nlc3NfdG9rZW4iOnt9fQ==\"");
                    }
                    return response;
                default: throw new InvalidOperationException("Unexpected fake request.");
            }
        });
        var change = (await calendar.Destination.PreviewAsync(Clear, null, default)).Actions.Single();

        // Act
        var failure = await Assert.ThrowsAsync<CalendarChangeFailureException>(() =>
            calendar.Destination.ApplyAsync(Destination, change, new Dictionary<string, string>(), Guard, default));

        // Assert
        Assert.Equal((kind, code), (failure.Kind, failure.ErrorCode));
        Assert.Equal(1, deletes);
    }

    [Theory]
    [InlineData("attendees")]
    [InlineData("version")]
    [InlineData("read-only")]
    [InlineData("precondition")]
    public async Task DoesNotWriteUnverifiedEditsOrAnnounceStaleWritesAsCommitted(string change)
    {
        // Arrange
        var preview = Event("active", Time);
        var current = (JsonObject)preview.DeepClone();
        if (change == "attendees") current["attendees"] = new JsonArray(new JsonObject());
        if (change == "version") current["changeKey"] = "changed";
        var applying = false;
        var writes = 0;
        using var calendar = Calendars(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1.0/me/calendars/dest" => Calendar("dest", !applying || change != "read-only"),
            "/v1.0/me/calendars/dest/calendarView" => Page(preview),
            _ when request.Method == HttpMethod.Get => current,
            _ => ResponseAfterPrecondition(),
        });
        var action = (await calendar.Destination.PreviewAsync(Clear, null, default)).Actions.Single();
        applying = true;

        // Act
        var failure = await Assert.ThrowsAsync<CalendarChangeFailureException>(() => calendar.Destination.ApplyAsync(Destination,
            action, new Dictionary<string, string>(), Guard, default));

        // Assert
        Assert.Equal(change == "read-only" ? "calendar_read_only" : "calendar_stale", failure.ErrorCode);
        Assert.Equal(change == "precondition" ? 1 : 0, writes);
        return;

        HttpResponseMessage ResponseAfterPrecondition()
        {
            writes++;
            return new(HttpStatusCode.PreconditionFailed);
        }
    }

    [Theory]
    [InlineData("https://outside.example/v1.0/me/calendars/dest/calendarView")]
    [InlineData("https://graph.microsoft.com/v1.0/me/calendars/other/calendarView")]
    public async Task RejectsNextLinksThatLeaveTheSelectedGraphCollection(string nextLink)
    {
        // Arrange
        var requests = 0;
        using var calendar = Calendars(request =>
        {
            requests++;
            return request.RequestUri!.AbsolutePath.EndsWith("/calendarView", StringComparison.Ordinal)
                ? new JsonObject { ["value"] = new JsonArray(), ["@odata.nextLink"] = nextLink }
                : Calendar("dest", true);
        });

        // Act
        var failed = await Assert.ThrowsAsync<CalendarChangeFailureException>(() =>
            calendar.Destination.PreviewAsync(Clear, null, default));

        // Assert
        Assert.Equal("calendar_paging", failed.ErrorCode);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData("/v1.0/me/calendars/AAMkSynthetic=")]
    [InlineData("/v1.0/me/calendars('AAMkSynthetic=')")]
    public async Task PreviewsEveryCalendarViewPageWhenGraphUsesAnEquivalentCalendarPath(string path)
    {
        // Arrange
        var next = "https://graph.microsoft.com" + path + "/calendarView?%24skip=10";
        var methods = new List<HttpMethod>();
        var calendarPaths = new List<string>();
        using var calendar = Calendars(request =>
        {
            methods.Add(request.Method);
            var uri = request.RequestUri!;
            if (uri.AbsoluteUri == next)
            {
                return Page(Event("second", Time));
            }
            if (uri.AbsolutePath == "/v1.0/me/calendars/AAMkSynthetic%3D/calendarView")
            {
                var page = Page(Event("first", Time));
                page["@odata.nextLink"] = next;
                return page;
            }
            calendarPaths.Add(uri.AbsolutePath);
            return Calendar("AAMkSynthetic=", true);
        });
        var request = Clear with { Destination = Destination with { CalendarId = "AAMkSynthetic=" } };

        // Act
        var plan = await calendar.Destination.PreviewAsync(request, null, default);

        // Assert
        Assert.Equal(["first", "second"], plan.Actions.Select(change => change.EventId));
        Assert.All(methods, method => Assert.Equal(HttpMethod.Get, method));
        Assert.Equal("/v1.0/me/calendars/AAMkSynthetic%3D", Assert.Single(calendarPaths));
    }

    [Fact]
    public async Task PreviewingAnImportPlansACopyWithoutWriting()
    {
        // Arrange
        using var canvas = new CopiedCalendar();

        // Act
        var plan = await canvas.Accounts.Destination.PreviewAsync(Import, canvas.Accounts.Source, default);

        // Assert
        Assert.Single(plan.Actions);
        Assert.Equal(0, canvas.Writes);
    }

    [Fact]
    public async Task ACopyIsWrittenWithACanvasV1TagAndWithoutInvitations()
    {
        // Arrange
        using var canvas = new CopiedCalendar();
        var action = Assert.Single((await canvas.Accounts.Destination.PreviewAsync(Import, canvas.Accounts.Source, default)).Actions);

        // Act
        var id = await canvas.Accounts.Destination.ApplyAsync(Destination, action, new Dictionary<string, string>(), Guard, default);

        // Assert
        Assert.Equal("copy", id);
        Assert.Equal(1, canvas.Writes);
        Assert.Equal("v1:vaovk12-AApEYWZfCG_DvKKrcfG4nrdq:oKNcEtDYpBDPRtUYZPXLc98OrlGfx6lQ:Sc7fSTHvwEmuK08f6ZfGffq1Rqr2qL2Z",
            canvas.Copy["singleValueExtendedProperties"]!.AsArray()[0]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACanvasV1CopyOfAnUnchangedSourceNeedsNoChanges()
    {
        // Arrange
        using var canvas = new CopiedCalendar();
        await canvas.CopyAsCanvasV1Async();

        // Act
        var plan = await canvas.Accounts.Destination.PreviewAsync(Import, canvas.Accounts.Source, default);

        // Assert
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public async Task ARenamedSourcePlansAnUpdateOfItsCanvasV1Copy()
    {
        // Arrange
        using var canvas = new CopiedCalendar();
        await canvas.CopyAsCanvasV1Async();
        canvas.Source["subject"] = "Renamed";

        // Act
        var plan = await canvas.Accounts.Destination.PreviewAsync(Import, canvas.Accounts.Source, default);

        // Assert
        var update = Assert.Single(plan.Actions);
        Assert.Equal("Update", update.Label);
        Assert.Equal("copy", update.EventId);
    }

    [Fact]
    public async Task AnUpdateChangesTheCopyInPlaceWithoutInvitations()
    {
        // Arrange
        using var canvas = new CopiedCalendar();
        await canvas.CopyAsCanvasV1Async();
        canvas.Source["subject"] = "Renamed";
        var update = Assert.Single((await canvas.Accounts.Destination.PreviewAsync(Import, canvas.Accounts.Source, default)).Actions);

        // Act
        var id = await canvas.Accounts.Destination.ApplyAsync(Destination, update, new Dictionary<string, string>(), Guard, default);

        // Assert
        Assert.Null(id);
        Assert.Equal(2, canvas.Writes);
    }

    /// <summary>
    /// A source event with an attendee and a destination calendar whose fake Graph checks that copies and updates never
    /// carry attendees, so no invitations are sent.
    /// </summary>
    private sealed class CopiedCalendar : IDisposable
    {
        private readonly List<JsonObject> _destinationEvents = [];

        public CopiedCalendar()
        {
            Source["subject"] = "Café ☕";
            Source["attendees"] = new JsonArray(new JsonObject { ["emailAddress"] = new JsonObject { ["address"] = "not-sent@example.test" } });
            Accounts = Calendars(Respond);
        }

        public JsonObject Source { get; } = Event("source-event", Time);

        public CalendarAccounts Accounts { get; }

        public int Writes { get; private set; }

        public JsonObject Copy => _destinationEvents[0];

        /// <summary>Copies the source, then keeps only the tag property the JavaScript implementation wrote.</summary>
        public async Task CopyAsCanvasV1Async()
        {
            var action = Assert.Single((await Accounts.Destination.PreviewAsync(Import, Accounts.Source, default)).Actions);
            await Accounts.Destination.ApplyAsync(Destination, action, new Dictionary<string, string>(), Guard, default);
            Copy["singleValueExtendedProperties"]!.AsArray().RemoveAt(1);
        }

        private object Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/v1.0/me/calendars/dest/events", path);
                var copy = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                Assert.False(copy.ContainsKey("attendees"));
                Assert.NotNull(copy["transactionId"]);
                var tag = Assert.Single(copy["singleValueExtendedProperties"]!.AsArray(), p => p!["id"]!.GetValue<string>() == Tag);
                Assert.StartsWith("v1:", tag!["value"]!.GetValue<string>());
                copy.Remove("transactionId");
                copy["id"] = "copy";
                copy["type"] = "singleInstance";
                copy["attendees"] = new JsonArray();
                copy["isOrganizer"] = true;
                copy["changeKey"] = "version";
                _destinationEvents.Add(copy);
                Writes++;
                return copy;
            }
            if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal("/v1.0/me/calendars/dest/events/copy", path);
                Assert.Equal("W/\"version\"", Assert.Single(request.Headers.IfMatch).ToString());
                using var parsed = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.False(parsed.RootElement.TryGetProperty("attendees", out _));
                Assert.False(parsed.RootElement.TryGetProperty("transactionId", out _));
                Writes++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return path switch
            {
                "/v1.0/me/calendars/src" => Calendar("src", false),
                "/v1.0/me/calendars/dest" => Calendar("dest", true),
                "/v1.0/me/calendars/src/calendarView" => Page(Source),
                "/v1.0/me/calendars/dest/calendarView" => Page(), // Destination copy moved out of the view.
                "/v1.0/me/calendars/dest/events" => Page([.. _destinationEvents]),
                "/v1.0/me/calendars/dest/events/copy" => _destinationEvents[0],
                _ => throw new InvalidOperationException("Unexpected fake request."),
            };
        }

        public void Dispose() => Accounts.Dispose();
    }

    [Fact]
    public async Task ReplacesAnEarlierStandaloneCopyWhenItsSourceBecomesRecurring()
    {
        // Arrange
        var source = Event("source-event", Time);
        JsonObject? sourceMaster = null;
        var destinationEvents = new List<JsonObject>();
        using var calendar = Calendars(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post)
            {
                var copy = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                copy.Remove("transactionId");
                copy["id"] = "copy";
                copy["type"] = "singleInstance";
                copy["attendees"] = new JsonArray();
                copy["isOrganizer"] = true;
                copy["isCancelled"] = false;
                copy["changeKey"] = "version";
                destinationEvents.Add(copy);
                return copy;
            }
            return path switch
            {
                "/v1.0/me/calendars/src" => Calendar("src", false),
                "/v1.0/me/calendars/dest" => Calendar("dest", true),
                "/v1.0/me/calendars/src/calendarView" => sourceMaster is null ? Page(source) : Page(Occurrence("source-instance", Time, "source-event")),
                "/v1.0/me/calendars/src/events/source-event" => sourceMaster!,
                "/v1.0/me/calendars/src/events" => Page(sourceMaster!),
                "/v1.0/me/calendars/dest/calendarView" => Page([.. destinationEvents]),
                "/v1.0/me/calendars/dest/events" => Page([.. destinationEvents]),
                _ => throw new InvalidOperationException("Unexpected fake request."),
            };
        });
        var add = (await calendar.Destination.PreviewAsync(Import, calendar.Source, default)).Actions.Single();
        await calendar.Destination.ApplyAsync(Destination, add, new Dictionary<string, string>(), Guard, default);

        sourceMaster = Event("source-event", Time, "seriesMaster");
        sourceMaster["exceptionOccurrences"] = new JsonArray();
        sourceMaster["cancelledOccurrences"] = new JsonArray();
        sourceMaster["recurrence"] = JsonNode.Parse("""
            {"pattern":{"type":"weekly","interval":1,"daysOfWeek":["sunday"],"firstDayOfWeek":"sunday"},
             "range":{"type":"endDate","startDate":"2026-03-08","endDate":"2026-03-29","recurrenceTimeZone":"UTC"}}
            """);
        var request = Import with { RemoveMissing = true };

        // Act
        var plan = await calendar.Destination.PreviewAsync(request, calendar.Source, default);

        // Assert
        Assert.Equal(new[] { "Add series", "Replace earlier standalone copy" }, plan.Actions.Select(a => a.Label));
        Assert.Equal("copy", plan.Actions[1].EventId);
    }

    [Fact]
    public async Task AnOpenEndedSeriesPlansItsOutOfWindowEditsAndCancellationsWithoutWriting()
    {
        // Arrange
        using var series = new OpenEndedSeries();

        // Act
        var plan = await series.Accounts.Destination.PreviewAsync(Import, series.Accounts.Source, default);

        // Assert
        Assert.Equal(new[] { "Add series", "Edit occurrence", "Cancel occurrence" }, plan.Actions.Select(a => a.Label));
        Assert.Contains("no end date", plan.Actions[0].Details);
        Assert.Contains("2026-03-22T09:00:00Z", plan.Actions[1].Details);
        Assert.Contains("2026-03-15", plan.Actions[2].Details);
        Assert.Equal(plan.Actions[0].Key, plan.Actions[1].MasterKey);
        Assert.Empty(series.Order);
    }

    [Fact]
    public async Task AddingAnOpenEndedSeriesCreatesItsMaster()
    {
        // Arrange
        using var series = new OpenEndedSeries();
        var plan = await series.Accounts.Destination.PreviewAsync(Import, series.Accounts.Source, default);

        // Act
        var id = await series.Accounts.Destination.ApplyAsync(Destination, plan.Actions[0], new Dictionary<string, string>(), Guard, default);

        // Assert
        Assert.Equal("dest-master", id);
        Assert.Equal([HttpMethod.Post], series.Order);
    }

    [Fact]
    public async Task AnInterruptedSeriesResumesWithoutCreatingItAgain()
    {
        // Arrange
        using var series = new OpenEndedSeries();
        await series.AddSeriesAsync();

        // Act
        var resume = await series.Accounts.Destination.PreviewAsync(Import, series.Accounts.Source, default);

        // Assert
        Assert.Equal(new[] { "Edit occurrence", "Cancel occurrence" }, resume.Actions.Select(a => a.Label));
    }

    [Theory]
    [InlineData(0, "PATCH")]
    [InlineData(1, "DELETE")]
    public async Task EachResumedOccurrenceChangeIsAConditionalWriteToTheCopiedSeries(int index, string method)
    {
        // Arrange
        using var series = new OpenEndedSeries();
        await series.AddSeriesAsync();
        var resume = await series.Accounts.Destination.PreviewAsync(Import, series.Accounts.Source, default);
        foreach (var earlier in resume.Actions.Take(index))
        {
            await series.Accounts.Destination.ApplyAsync(Destination, earlier, new Dictionary<string, string>(), Guard, default);
        }

        // Act
        var id = await series.Accounts.Destination.ApplyAsync(Destination, resume.Actions[index],
            new Dictionary<string, string>(), Guard, default);

        // Assert
        Assert.Null(id);
        Assert.Equal(new HttpMethod(method), series.Order[^1]);
        Assert.Equal(index + 2, series.Order.Count);
    }

    [Fact]
    public async Task ACompletedSeriesCopyNeedsNoChanges()
    {
        // Arrange
        using var series = new OpenEndedSeries();
        await series.CopyAllAsync();

        // Act
        var plan = await series.Accounts.Destination.PreviewAsync(Import, series.Accounts.Source, default);

        // Assert
        Assert.Empty(plan.Actions);
    }

    [Fact]
    public async Task ASeriesWhoseCancelledOccurrencesCantBeReadFailsThePreview()
    {
        // Arrange
        using var series = new OpenEndedSeries();
        await series.CopyAllAsync();
        series.SourceMaster.Remove("cancelledOccurrences");

        // Act & Assert
        await Assert.ThrowsAsync<CalendarChangeFailureException>(() => series.Accounts.Destination.PreviewAsync(Import, series.Accounts.Source, default));
    }

    /// <summary>
    /// A weekly source series with no end date, an occurrence edited out of the preview window and a cancelled
    /// occurrence, and a destination whose fake Graph records each write's method.
    /// </summary>
    private sealed class OpenEndedSeries : IDisposable
    {
        private const string Moved = "2026-03-22T09:00:00";
        private readonly JsonObject _sourceOccurrence = Occurrence("source-instance", Time, "source-master");
        private readonly JsonObject _edited = Occurrence("dest-edit", Moved, "dest-master");
        private readonly JsonObject _cancelled = Occurrence("dest-cancel", "2026-03-15T09:00:00", "dest-master");
        private JsonObject? _destinationMaster;

        public OpenEndedSeries()
        {
            var sourceEdit = Occurrence("source-edit", Moved, "source-master");
            sourceEdit["type"] = "exception";
            sourceEdit["start"] = At("2026-03-23T10:00:00");
            sourceEdit["end"] = At("2026-03-23T10:30:00");
            SourceMaster["exceptionOccurrences"] = new JsonArray(sourceEdit);
            SourceMaster["cancelledOccurrences"] = new JsonArray("OID.source-master.2026-03-15");
            SourceMaster["recurrence"] = JsonNode.Parse("""
                {"pattern":{"type":"weekly","interval":1,"daysOfWeek":["sunday"],"firstDayOfWeek":"sunday"},
                 "range":{"type":"noEnd","startDate":"2026-03-01","recurrenceTimeZone":"UTC"}}
                """);
            Accounts = Calendars(Respond);
        }

        public JsonObject SourceMaster { get; } = Event("source-master", "2026-03-01T09:00:00", "seriesMaster");

        public CalendarAccounts Accounts { get; }

        public List<HttpMethod> Order { get; } = [];

        /// <summary>Copies only the series master, as an import interrupted before its occurrence changes would.</summary>
        public async Task AddSeriesAsync()
        {
            var plan = await Accounts.Destination.PreviewAsync(Import, Accounts.Source, default);
            await Accounts.Destination.ApplyAsync(Destination, plan.Actions[0], new Dictionary<string, string>(), Guard, default);
        }

        /// <summary>Copies the series master and then its occurrence changes.</summary>
        public async Task CopyAllAsync()
        {
            await AddSeriesAsync();
            foreach (var action in (await Accounts.Destination.PreviewAsync(Import, Accounts.Source, default)).Actions)
            {
                await Accounts.Destination.ApplyAsync(Destination, action, new Dictionary<string, string>(), Guard, default);
            }
        }

        private object Respond(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = Uri.UnescapeDataString(request.RequestUri.Query);
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/v1.0/me/calendars/dest/events", path);
                var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                Assert.False(body.ContainsKey("attendees"));
                Assert.NotNull(body["transactionId"]);
                body["id"] = "dest-master";
                body["type"] = "seriesMaster";
                body["exceptionOccurrences"] = new JsonArray();
                body["cancelledOccurrences"] = new JsonArray();
                body["originalStartTimeZone"] = "UTC";
                body["attendees"] = new JsonArray();
                body["isOrganizer"] = true;
                body["changeKey"] = "version";
                _destinationMaster = body;
                Order.Add(request.Method);
                return body;
            }
            if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal("/v1.0/me/calendars/dest/events/dest-edit", path);
                Assert.Single(request.Headers.IfMatch);
                var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                foreach (var pair in body) _edited[pair.Key] = pair.Value?.DeepClone();
                _edited["type"] = "exception";
                _destinationMaster!["exceptionOccurrences"] = new JsonArray(_edited);
                Order.Add(request.Method);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal("/v1.0/me/calendars/dest/events/dest-cancel", path);
                Assert.Single(request.Headers.IfMatch);
                _destinationMaster!["cancelledOccurrences"] = new JsonArray("OID.dest-master.2026-03-15");
                Order.Add(request.Method);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return path switch
            {
                "/v1.0/me/calendars/src" => Calendar("src", false),
                "/v1.0/me/calendars/dest" => Calendar("dest", true),
                "/v1.0/me/calendars/src/calendarView" => Page(_sourceOccurrence),
                "/v1.0/me/calendars/src/events/source-master" => SourceMaster,
                "/v1.0/me/calendars/dest/calendarView" => Page(),
                "/v1.0/me/calendars/dest/events" => _destinationMaster is null ? Page() : Page(_destinationMaster),
                "/v1.0/me/calendars/dest/events/dest-master" => _destinationMaster!,
                "/v1.0/me/calendars/dest/events/dest-edit" => _edited,
                "/v1.0/me/calendars/dest/events/dest-cancel" => _cancelled,
                "/v1.0/me/events/dest-master/instances" => query.Contains("2026-03-20", StringComparison.Ordinal) ? Page(_edited) : Page(_cancelled),
                _ => throw new InvalidOperationException("Unexpected fake request."),
            };
        }

        public void Dispose() => Accounts.Dispose();
    }

    private static CalendarAccounts Calendars(Func<HttpRequestMessage, object> response) => new(new Transport(response));

    /// <summary>The destination and source Outlook accounts' calendar write features, sharing one fake Graph.</summary>
    private sealed class CalendarAccounts : IDisposable
    {
        private readonly IHost _host;
        private readonly HttpClient _accountClient = MicrosoftTestServices.UnusedAccountClient("Calendar changes");

        public CalendarAccounts(HttpMessageHandler transport)
        {
            var builder = MicrosoftTestServices.CreateBuilder();
            builder.Services.AddHttpClient(MicrosoftTestServices.CalendarWriteClient).ConfigurePrimaryHttpMessageHandler(() => transport);
            _host = builder.Build();
            Destination = Bind(GraphCalendarChangesTests.Destination.Connection);
            Source = Bind(GraphCalendarChangesTests.Source.Connection);
        }

        public ICalendarWriteFeature Destination { get; }
        public ICalendarWriteFeature Source { get; }

        private ICalendarWriteFeature Bind(string alias) => MicrosoftTestServices.Bind<ICalendarWriteFeature>(_host.Services,
            _accountClient, "fake-" + alias, alias, "oidc-subject-" + alias);

        public void Dispose()
        {
            _host.Dispose();
            _accountClient.Dispose();
        }
    }

    private static JsonObject Calendar(string id, bool canEdit) => new() { ["id"] = id, ["name"] = id, ["canEdit"] = canEdit };

    private static JsonObject At(string time) => new() { ["dateTime"] = time, ["timeZone"] = "UTC" };

    private static JsonObject Event(string id, string time, string type = "singleInstance") => new()
    {
        ["id"] = id, ["type"] = type, ["subject"] = "Example", ["start"] = At(time), ["end"] = At(time[..11] + "23:59:00"),
        ["isAllDay"] = false, ["isCancelled"] = false, ["originalStartTimeZone"] = "UTC", ["attendees"] = new JsonArray(),
        ["isOrganizer"] = true, ["changeKey"] = "version",
    };

    private static JsonObject Occurrence(string id, string time, string master)
    {
        var value = Event(id, time, "occurrence");
        value["seriesMasterId"] = master;
        value["originalStart"] = time + "Z";
        return value;
    }

    private static JsonObject Page(params JsonObject[] rows) => new() { ["value"] = new JsonArray(rows.Select(r => r.DeepClone()).ToArray()) };

    private static Task<IAsyncDisposable> Guard(CancellationToken _) => Task.FromResult<IAsyncDisposable>(new Scope(() => { }));

    private sealed class Scope(Action onDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            onDispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Transport(Func<HttpRequestMessage, object> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("graph.microsoft.com", request.RequestUri!.Host);
            Assert.StartsWith("fake-", request.Headers.Authorization!.Parameter);
            // Graph /me ids differ from the grant's OIDC subject; canvas tags are keyed by the Graph id.
            var result = request.RequestUri.AbsolutePath == "/v1.0/me"
                ? new JsonObject { ["id"] = request.Headers.Authorization.Parameter!["fake-".Length..] }
                : response(request);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(result is HttpResponseMessage message ? message :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(((JsonObject)result).ToJsonString()) });
        }
    }
}
