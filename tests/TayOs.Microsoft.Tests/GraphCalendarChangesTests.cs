using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Providers.Microsoft.Tests;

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
    public async Task ClearsOnlyAppointmentStartsInRangeAndHoldsTheGuardThroughTheConditionalDelete()
    {
        var active = Event("active", Time);
        var meeting = Event("meeting", Time);
        meeting["attendees"] = new JsonArray(new JsonObject());
        var series = Event("master", Time, "seriesMaster");
        var end = Event("end", "2026-03-09T00:00:00");
        var spanning = Event("spanning", "2026-03-07T23:30:00");
        spanning["end"] = At("2026-03-08T00:30:00");
        var guardOpen = false;
        var deletes = 0;
        using var stop = new CancellationTokenSource();
        using var calendar = Calendars(request =>
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/v1.0/me/calendars/dest": return Calendar("dest", true);
                case "/v1.0/me/calendars/dest/calendarView": return Page(meeting, end, active, spanning, series);
                case "/v1.0/me/calendars/dest/events/active" when request.Method == HttpMethod.Get: return active;
                case "/v1.0/me/calendars/dest/events/active":
                    Assert.Equal(HttpMethod.Delete, request.Method);
                    Assert.Equal("W/\"version\"", Assert.Single(request.Headers.IfMatch).ToString());
                    Assert.True(guardOpen);
                    stop.Cancel();
                    deletes++;
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                default: throw new InvalidOperationException("Unexpected fake request.");
            }
        });
        var plan = await calendar.Destination.PreviewAsync(Clear, null, default);

        var change = Assert.Single(plan.Actions);
        Assert.Equal("active", change.EventId);
        Assert.DoesNotContain("master", change.Key);
        Assert.Contains(Time, change.Details);
        Assert.Null(await calendar.Destination.ApplyAsync(Destination, change, new Dictionary<string, string>(), token =>
        {
            Assert.Equal(stop.Token, token);
            guardOpen = true;
            return Task.FromResult<IAsyncDisposable>(new Scope(() => guardOpen = false));
        }, stop.Token));
        Assert.False(guardOpen);
        Assert.Equal(1, deletes);
    }

    [Fact]
    public async Task SendsPreviewQueriesThroughTheSdkWithTheExistingFieldsBoundsAndPreferences()
    {
        var queries = new List<string>();
        using var calendar = Calendars(request =>
        {
            Assert.Equal("outlook.timezone=\"UTC\", IdType=\"ImmutableId\"", string.Join(", ", request.Headers.GetValues("Prefer")));
            queries.Add(Uri.UnescapeDataString(request.RequestUri!.PathAndQuery));
            return request.RequestUri.AbsolutePath == "/v1.0/me/calendars/dest" ? Calendar("dest", true) : Page();
        });

        await calendar.Destination.PreviewAsync(Clear, null, default);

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
        var change = Assert.Single((await calendar.Destination.PreviewAsync(Clear, null, default)).Actions);

        var failure = await Assert.ThrowsAsync<CalendarChangeFailureException>(() =>
            calendar.Destination.ApplyAsync(Destination, change, new Dictionary<string, string>(), Guard, default));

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
        var plan = await calendar.Destination.PreviewAsync(Clear, null, default);
        applying = true;

        var failure = await Assert.ThrowsAsync<CalendarChangeFailureException>(() => calendar.Destination.ApplyAsync(Destination,
            Assert.Single(plan.Actions), new Dictionary<string, string>(), Guard, default));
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
        var requests = 0;
        using var calendar = Calendars(request =>
        {
            requests++;
            return request.RequestUri!.AbsolutePath.EndsWith("/calendarView", StringComparison.Ordinal)
                ? new JsonObject { ["value"] = new JsonArray(), ["@odata.nextLink"] = nextLink }
                : Calendar("dest", true);
        });

        var failed = await Assert.ThrowsAsync<CalendarChangeFailureException>(() =>
            calendar.Destination.PreviewAsync(Clear, null, default));
        Assert.Equal("calendar_paging", failed.ErrorCode);
        Assert.Equal(2, requests);
    }

    [Theory]
    [InlineData("/v1.0/me/calendars/AAMkSynthetic=")]
    [InlineData("/v1.0/me/calendars('AAMkSynthetic=')")]
    public async Task PreviewsEveryCalendarViewPageWhenGraphUsesAnEquivalentCalendarPath(string path)
    {
        var next = "https://graph.microsoft.com" + path + "/calendarView?%24skip=10";
        using var calendar = Calendars(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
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
            Assert.Equal("/v1.0/me/calendars/AAMkSynthetic%3D", uri.AbsolutePath);
            return Calendar("AAMkSynthetic=", true);
        });

        var request = Clear with { Destination = Destination with { CalendarId = "AAMkSynthetic=" } };
        var plan = await calendar.Destination.PreviewAsync(request, null, default);

        Assert.Equal(["first", "second"], plan.Actions.Select(change => change.EventId));
    }

    [Fact]
    public async Task UnderstandsCanvasV1CopiesAndUpdatesWithoutInvitations()
    {
        var source = Event("source-event", Time);
        source["subject"] = "Café ☕";
        source["attendees"] = new JsonArray(new JsonObject { ["emailAddress"] = new JsonObject { ["address"] = "not-sent@example.test" } });
        var destinationEvents = new List<JsonObject>();
        var writes = 0;
        using var calendar = Calendars(request =>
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
                destinationEvents.Add(copy);
                writes++;
                return copy;
            }
            if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal("/v1.0/me/calendars/dest/events/copy", path);
                Assert.Equal("W/\"version\"", Assert.Single(request.Headers.IfMatch).ToString());
                using var parsed = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.False(parsed.RootElement.TryGetProperty("attendees", out _));
                Assert.False(parsed.RootElement.TryGetProperty("transactionId", out _));
                writes++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return path switch
            {
                "/v1.0/me/calendars/src" => Calendar("src", false),
                "/v1.0/me/calendars/dest" => Calendar("dest", true),
                "/v1.0/me/calendars/src/calendarView" => Page(source),
                "/v1.0/me/calendars/dest/calendarView" => Page(), // Destination copy moved out of the view.
                "/v1.0/me/calendars/dest/events" => Page([.. destinationEvents]),
                "/v1.0/me/calendars/dest/events/copy" => destinationEvents[0],
                _ => throw new InvalidOperationException("Unexpected fake request."),
            };
        });
        var plan = await calendar.Destination.PreviewAsync(Import, calendar.Source, default);
        var action = Assert.Single(plan.Actions);
        Assert.Equal(0, writes);
        Assert.Equal("copy", await calendar.Destination.ApplyAsync(Destination, action, new Dictionary<string, string>(), Guard, default));
        // The JavaScript implementation wrote only this property (no supplemental source ID).
        var properties = destinationEvents[0]["singleValueExtendedProperties"]!.AsArray();
        properties.RemoveAt(1);
        Assert.Equal("v1:vaovk12-AApEYWZfCG_DvKKrcfG4nrdq:oKNcEtDYpBDPRtUYZPXLc98OrlGfx6lQ:Sc7fSTHvwEmuK08f6ZfGffq1Rqr2qL2Z",
            properties[0]!["value"]!.GetValue<string>());
        Assert.Empty((await calendar.Destination.PreviewAsync(Import, calendar.Source, default)).Actions);
        source["subject"] = "Renamed";
        var update = Assert.Single((await calendar.Destination.PreviewAsync(Import, calendar.Source, default)).Actions);
        Assert.Equal("Update", update.Label);
        Assert.Equal("copy", update.EventId);
        Assert.Null(await calendar.Destination.ApplyAsync(Destination, update, new Dictionary<string, string>(), Guard, default));
        Assert.Equal(2, writes);
    }

    [Fact]
    public async Task ReplacesAnEarlierStandaloneCopyWhenItsSourceBecomesRecurring()
    {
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
        var add = Assert.Single((await calendar.Destination.PreviewAsync(Import, calendar.Source, default)).Actions);
        Assert.Equal("copy", await calendar.Destination.ApplyAsync(Destination, add, new Dictionary<string, string>(), Guard, default));

        sourceMaster = Event("source-event", Time, "seriesMaster");
        sourceMaster["exceptionOccurrences"] = new JsonArray();
        sourceMaster["cancelledOccurrences"] = new JsonArray();
        sourceMaster["recurrence"] = JsonNode.Parse("""
            {"pattern":{"type":"weekly","interval":1,"daysOfWeek":["sunday"],"firstDayOfWeek":"sunday"},
             "range":{"type":"endDate","startDate":"2026-03-08","endDate":"2026-03-29","recurrenceTimeZone":"UTC"}}
            """);
        var plan = await calendar.Destination.PreviewAsync(Import with { RemoveMissing = true }, calendar.Source, default);

        Assert.Equal(new[] { "Add series", "Replace earlier standalone copy" }, plan.Actions.Select(a => a.Label));
        Assert.Equal("copy", plan.Actions[1].EventId);
    }

    [Fact]
    public async Task PlansOutOfWindowExceptionsAndResumesInterruptedSeriesWithoutCreatingItAgain()
    {
        const string moved = "2026-03-22T09:00:00";
        var sourceMaster = Event("source-master", "2026-03-01T09:00:00", "seriesMaster");
        var sourceOccurrence = Occurrence("source-instance", Time, "source-master");
        var sourceEdit = Occurrence("source-edit", moved, "source-master");
        sourceEdit["type"] = "exception";
        sourceEdit["start"] = At("2026-03-23T10:00:00");
        sourceEdit["end"] = At("2026-03-23T10:30:00");
        sourceMaster["exceptionOccurrences"] = new JsonArray(sourceEdit);
        sourceMaster["cancelledOccurrences"] = new JsonArray("OID.source-master.2026-03-15");
        sourceMaster["recurrence"] = JsonNode.Parse("""
            {"pattern":{"type":"weekly","interval":1,"daysOfWeek":["sunday"],"firstDayOfWeek":"sunday"},
             "range":{"type":"noEnd","startDate":"2026-03-01","recurrenceTimeZone":"UTC"}}
            """);
        JsonObject? destinationMaster = null;
        var order = new List<HttpMethod>();
        var edited = Occurrence("dest-edit", moved, "dest-master");
        var cancelled = Occurrence("dest-cancel", "2026-03-15T09:00:00", "dest-master");
        using var calendar = Calendars(request =>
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
                destinationMaster = body;
                order.Add(request.Method);
                return body;
            }
            if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal("/v1.0/me/calendars/dest/events/dest-edit", path);
                Assert.Single(request.Headers.IfMatch);
                var body = JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                foreach (var pair in body) edited[pair.Key] = pair.Value?.DeepClone();
                edited["type"] = "exception";
                destinationMaster!["exceptionOccurrences"] = new JsonArray(edited);
                order.Add(request.Method);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal("/v1.0/me/calendars/dest/events/dest-cancel", path);
                Assert.Single(request.Headers.IfMatch);
                destinationMaster!["cancelledOccurrences"] = new JsonArray("OID.dest-master.2026-03-15");
                order.Add(request.Method);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return path switch
            {
                "/v1.0/me/calendars/src" => Calendar("src", false),
                "/v1.0/me/calendars/dest" => Calendar("dest", true),
                "/v1.0/me/calendars/src/calendarView" => Page(sourceOccurrence),
                "/v1.0/me/calendars/src/events/source-master" => sourceMaster,
                "/v1.0/me/calendars/dest/calendarView" => Page(),
                "/v1.0/me/calendars/dest/events" => destinationMaster is null ? Page() : Page(destinationMaster),
                "/v1.0/me/calendars/dest/events/dest-master" => destinationMaster!,
                "/v1.0/me/calendars/dest/events/dest-edit" => edited,
                "/v1.0/me/calendars/dest/events/dest-cancel" => cancelled,
                "/v1.0/me/events/dest-master/instances" => query.Contains("2026-03-20", StringComparison.Ordinal) ? Page(edited) : Page(cancelled),
                _ => throw new InvalidOperationException("Unexpected fake request."),
            };
        });
        var first = await calendar.Destination.PreviewAsync(Import, calendar.Source, default);
        Assert.Equal(new[] { "Add series", "Edit occurrence", "Cancel occurrence" }, first.Actions.Select(a => a.Label));
        Assert.Contains("no end date", first.Actions[0].Details);
        Assert.Contains("2026-03-22T09:00:00Z", first.Actions[1].Details);
        Assert.Contains("2026-03-15", first.Actions[2].Details);
        Assert.Equal(first.Actions[0].Key, first.Actions[1].MasterKey);
        Assert.Empty(order);
        Assert.Equal("dest-master", await calendar.Destination.ApplyAsync(Destination, first.Actions[0],
            new Dictionary<string, string>(), Guard, default));

        var resume = await calendar.Destination.PreviewAsync(Import, calendar.Source, default);
        Assert.Equal(new[] { "Edit occurrence", "Cancel occurrence" }, resume.Actions.Select(a => a.Label));
        foreach (var action in resume.Actions)
        {
            Assert.Null(await calendar.Destination.ApplyAsync(Destination, action, new Dictionary<string, string>(), Guard, default));
        }
        Assert.Equal(new[] { HttpMethod.Post, HttpMethod.Patch, HttpMethod.Delete }, order);
        Assert.Empty((await calendar.Destination.PreviewAsync(Import, calendar.Source, default)).Actions);
        sourceMaster.Remove("cancelledOccurrences");
        await Assert.ThrowsAsync<CalendarChangeFailureException>(() => calendar.Destination.PreviewAsync(Import, calendar.Source, default));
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
