using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Agents;
using TayOs.Components.Panes.Agents.Sessions;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Agents;

[Trait("Category", "Unit")]
public sealed class CopilotSessionsTabTests
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SessionsOnlyOwnerCanReachAllSectionsWithoutRunCapabilities()
    {
        await using var ui = CreateContext(new FakeSessions(), out _);
        var tab = Render(ui);
        var sections = tab.Find("[aria-label='Agents sections']");

        Assert.Equal("Activity", sections.QuerySelector("[aria-current=page]")!.TextContent);
        Assert.Contains("No agent activity yet.", tab.Find("[data-state='no-activity']").TextContent);
        Assert.Equal(["Needs attention", "Live sessions"],
            tab.FindAll(".activity-tile__label").Select(label => label.TextContent));
        Assert.Empty(tab.FindAll(".activity-filter"));
        sections.QuerySelectorAll("button")[1].Click();
        Assert.Contains("Agent management isn't available.", tab.Find("[data-state='agents-view-unavailable']").TextContent);
        sections.QuerySelectorAll("button")[2].Click();
        Assert.Contains("Agent schedules aren't available.", tab.Find("[data-state='agents-view-unavailable']").TextContent);
        sections.QuerySelectorAll("button")[0].Click();
        Assert.NotNull(tab.Find("[data-state='no-activity']"));
    }

    [Fact]
    public async Task ListsSessionsNewestFirstWithStatusWorkflowJobStartAndDuration()
    {
        var source = new FakeSessions();
        source.Add(Alice, Session("done", CopilotSessionState.Completed, Now.AddMinutes(-5), Now.AddMinutes(-3).AddSeconds(-4)));
        source.Add(Alice, Session("old", CopilotSessionState.Failed, Now.AddHours(-3), Now.AddHours(-1).AddMinutes(-58)));
        source.Add(Alice, Session("live", CopilotSessionState.Running, Now.AddMinutes(-30)));
        await using var ui = CreateContext(source, out _);

        var tab = Render(ui);

        Assert.Equal(
            [("Session", "Summarize messages", "Completed", "Job done", "Dec 18, 11:55 UTC · 1m 56s"),
             ("Session", "Summarize messages", "Active", "Job live", "Dec 18, 11:30 UTC · 30m 00s"),
             ("Session", "Summarize messages", "Failed", "Job old", "Dec 18, 09:00 UTC · 1h 02m")],
            tab.FindAll(".activity-row").Select(row => (
                row.QuerySelector(".activity-row__kind")!.TextContent,
                row.QuerySelector(".activity-row__title")!.TextContent,
                row.QuerySelector(".status-chip")!.TextContent,
                row.QuerySelector(".activity-row__context")!.TextContent,
                Normalize(row.QuerySelector(".activity-row__facts")!.TextContent))).ToArray());
        Assert.Equal(["1", "1"], tab.FindAll(".activity-tile__count").Select(count => count.TextContent));
    }

    [Fact]
    public async Task LiveSessionsTileFiltersUntilCleared()
    {
        var source = new FakeSessions();
        source.Add(Alice, Session("live", CopilotSessionState.Running, Now.AddMinutes(-1)));
        source.Add(Alice, Session("failed", CopilotSessionState.Failed, Now.AddMinutes(-9), Now.AddMinutes(-8)));
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        tab.Find("[data-tile=LiveSessions]").Click();
        Assert.Equal("true", tab.Find("[data-tile=LiveSessions]").GetAttribute("aria-pressed"));
        Assert.Equal(["Job live"], tab.FindAll(".activity-row__context").Select(job => job.TextContent));

        tab.Find(".activity-summary__clear").Click();
        Assert.Equal("false", tab.Find("[data-tile=LiveSessions]").GetAttribute("aria-pressed"));
        Assert.Equal(2, tab.FindAll(".activity-row").Count);
        Assert.Empty(tab.FindAll(".activity-summary__clear"));
    }

    [Fact]
    public async Task SelectingAFilteredSessionOpensItsDetail()
    {
        // Arrange
        await using var ui = CreateContext(DoneAndFailedSessions(), out _);
        var tab = Render(ui);
        tab.Find("[data-tile=NeedsAttention]").Click();

        // Act
        tab.Find(".activity-row").Click();

        // Assert
        Assert.Equal(1, tab.Shell().DetailRequest);
        Assert.Equal("Back to activity", tab.Shell().BackLabel);
        Assert.Contains("Job failed", tab.Find(".copilot-session-meta").TextContent);
    }

    [Fact]
    public async Task GoingBackFromASessionKeepsItsFilterAndSelection()
    {
        // Arrange
        await using var ui = CreateContext(DoneAndFailedSessions(), out _);
        var tab = Render(ui);
        tab.Find("[data-tile=NeedsAttention]").Click();
        tab.Find(".activity-row").Click();

        // Act
        await tab.GoBackAsync();

        // Assert
        Assert.Equal("true", tab.Find("[data-tile=NeedsAttention]").GetAttribute("aria-pressed"));
        Assert.Equal("true", Assert.Single(tab.FindAll(".activity-row")).GetAttribute("aria-current"));
        Assert.Contains("Job failed", tab.Find(".copilot-session-meta").TextContent);
    }

    [Fact]
    public async Task SelectingASessionShowsItsEventsInOrderWithEncodedContent()
    {
        // Arrange
        await using var ui = CreateContext(EventsSource(), out _);
        var tab = Render(ui);

        // Act
        tab.Find(".activity-row").Click();

        // Assert
        var events = tab.FindAll(".copilot-session-event");
        Assert.Equal(["Prompt", "Tool call · search", "Tool result · search", "Tool failed · search", "Reply", "Run failed", "Reply"],
            events.Select(e => e.QuerySelector(".copilot-session-event__heading strong")!.TextContent));
        Assert.Equal("<script>alert('x')</script> **bold**", events[0].QuerySelector("pre")!.TextContent);
        Assert.Equal("\"<em>query</em>\":", events[1].QuerySelector(".tool-data__key")!.TextContent);
        Assert.Equal("\"<img src=https://example.test/x.png>\"", events[1].QuerySelector(".tool-data__value")!.TextContent);
        Assert.Equal(["string", "number"], events[1].QuerySelectorAll(".tool-data__type").Select(type => type.TextContent));
        Assert.Contains("Array (0 items)", events[2].TextContent);
        Assert.Equal("tool_timeout", events[3].QuerySelector("pre")!.TextContent);
        Assert.Equal("This event can no longer be read.", events[6].QuerySelector(".copilot-session-event__unreadable")!.TextContent);
        var detail = tab.DetailArticle();
        Assert.Empty(detail.QuerySelector("[role=log]")!.QuerySelectorAll("script, img, em, a, strong:not(.copilot-session-event__heading strong)"));
        Assert.Contains("&lt;script&gt;", detail.InnerHtml);
        Assert.Contains("Job done (attempt 1)", detail.TextContent);
        Assert.Equal("Completed", tab.DetailHeader().QuerySelector(".status-chip")!.TextContent);
        Assert.Equal("false", tab.Find(FlagsToggle).GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task ExpandingAToolCallValueShowsItsItems()
    {
        // Arrange
        await using var ui = CreateContext(EventsSource(), out _);
        var tab = Render(ui);
        tab.Find(".activity-row").Click();

        // Act
        tab.Find(FlagsToggle).Click();

        // Assert
        Assert.Equal("true", tab.Find(FlagsToggle).GetAttribute("aria-expanded"));
        Assert.Equal(["string", "number", "boolean", "null"],
            tab.FindAll(".tool-data__type").Select(type => type.TextContent));
        Assert.Equal(["\"<img src=https://example.test/x.png>\"", "2", "true", "null"],
            tab.FindAll(".tool-data__value").Select(value => value.TextContent));
    }

    [Fact]
    public async Task CollapsingAToolCallValueHidesItsItems()
    {
        // Arrange
        await using var ui = CreateContext(EventsSource(), out _);
        var tab = Render(ui);
        tab.Find(".activity-row").Click();
        tab.Find(FlagsToggle).Click();

        // Act
        tab.Find(FlagsToggle).Click();

        // Assert
        Assert.Equal("false", tab.Find(FlagsToggle).GetAttribute("aria-expanded"));
        Assert.Equal(2, tab.FindAll(".tool-data__value").Count);
    }

    [Fact]
    public async Task PromptsAndRepliesShowTheirJsonInTheViewerAndKeepTheirTextReadable()
    {
        var source = new FakeSessions();
        var session = Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        source.Add(Alice, session,
            Entry(1, CopilotSessionEntryKind.UserMessage, """  {"task":"<b>sort</b>","ids":[1,2]}  """ + "\n"),
            Entry(2, CopilotSessionEntryKind.AssistantMessage, """[{"done":true}]"""),
            Entry(3, CopilotSessionEntryKind.AssistantMessage, "Here is the plan:\n```json\n{\"steps\":2}\n```\nThen <i>wait</i>."),
            Entry(4, CopilotSessionEntryKind.UserMessage, "Use these:\n[\"a\", \"b\"]\nand\n  {\"limit\": 3}\n[1] is a note."),
            Entry(5, CopilotSessionEntryKind.AssistantMessage, "Result: {\"a\": 1\n{\"unclosed\": <img src=x>\n```json\n{bad}\n```"));
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        tab.Find(".activity-row").Click();

        var events = tab.FindAll(".copilot-session-event");
        Assert.Empty(events[0].QuerySelectorAll("pre"));
        Assert.Equal("▾ Object (2 properties)", Normalize(events[0].QuerySelector(".tool-data__toggle")!.TextContent));
        Assert.Equal(["\"task\":", "\"ids\":"], events[0].QuerySelectorAll(".tool-data__key").Select(key => key.TextContent));
        Assert.Equal("\"<b>sort</b>\"", events[0].QuerySelector(".tool-data__value")!.TextContent);

        Assert.Empty(events[1].QuerySelectorAll("pre"));
        Assert.Contains("Array (1 item)", events[1].TextContent);

        Assert.Equal(["Here is the plan:", "Then <i>wait</i>."], events[2].QuerySelectorAll("pre").Select(text => text.TextContent));
        Assert.Equal("\"steps\":", events[2].QuerySelector(".tool-data__key")!.TextContent);
        Assert.Equal("2", events[2].QuerySelector(".tool-data__value")!.TextContent);
        Assert.DoesNotContain("```", events[2].TextContent);

        Assert.Equal(["Use these:", "and", "[1] is a note."], events[3].QuerySelectorAll("pre").Select(text => text.TextContent));
        Assert.Equal(["▾ Array (2 items)", "▾ Object (1 property)"],
            events[3].QuerySelectorAll(".copilot-tool-data > .tool-data__toggle").Select(toggle => Normalize(toggle.TextContent)));
        Assert.Equal(["\"a\"", "\"b\"", "3"], events[3].QuerySelectorAll(".tool-data__value").Select(value => value.TextContent));

        Assert.Empty(events[4].QuerySelectorAll(".copilot-tool-data"));
        Assert.Equal("Result: {\"a\": 1\n{\"unclosed\": <img src=x>\n```json\n{bad}\n```", events[4].QuerySelector("pre")!.TextContent);

        Assert.Empty(tab.Find("[role=log]").QuerySelectorAll("b, i, img"));
        Assert.Contains("&lt;b&gt;sort&lt;/b&gt;", tab.Markup);
    }

    [Fact]
    public async Task TruncatedRepliesHidePaddingLikeToolData()
    {
        var source = new FakeSessions();
        var session = Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        var escapes = string.Concat(Enumerable.Repeat(@"\u034F\u200B", 60));
        var raw = string.Concat(Enumerable.Repeat("\u034F\u200B", 60));
        source.Add(Alice, session,
            Entry(1, CopilotSessionEntryKind.AssistantMessage, $"Found:\n[\"Preview{escapes}[TRUNCATED]"),
            Entry(2, CopilotSessionEntryKind.UserMessage, $"Literal {escapes} and{raw} padding"));
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        tab.Find(".activity-row").Click();

        Assert.Equal(["Found:\n[\"Preview[TRUNCATED]", $"Literal {escapes} and padding"], tab.FindAll("pre").Select(text => text.TextContent));
    }

    [Fact]
    public async Task SerializedToolResultDecodesStringsAndRemovesInvisiblePaddingWithoutChangingPlainTextFallback()
    {
        var source = new FakeSessions();
        var session = Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        // The source supplies the contents of a stored string as-is, including any embedded JSON escapes.
        var serialized = """[{"subject":"Caf\u00E9","body":"Preview\u06DD""" + string.Concat(Enumerable.Repeat(@"\u034F\u200B", 60)) + "\"}]";
        var invalid = """{unclosed: <img src=x> **bold**""";
        source.Add(Alice, session,
            Entry(1, CopilotSessionEntryKind.ToolResult, serialized, "search"),
            Entry(2, CopilotSessionEntryKind.ToolCall, invalid, "search"));
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        tab.Find(".activity-row").Click();
        tab.FindAll(".tool-data__toggle").Single(toggle => toggle.TextContent.Contains("[0]")).Click();

        Assert.Equal(["\"Café\"", "\"Preview\u06DD\"", invalid], tab.FindAll(".tool-data__value").Select(value => value.TextContent));
        Assert.DoesNotContain(@"\u034F", tab.Markup);
        Assert.DoesNotContain("\u034F", tab.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("\u200B", tab.Markup, StringComparison.Ordinal);
        Assert.Empty(tab.FindAll(".copilot-tool-data img, .copilot-tool-data strong"));
    }

    [Fact]
    public async Task AToolResultThatIsAValidAdaptiveCardShowsAsGeneratedCardAndAnythingElseKeepsTheJsonTree()
    {
        var source = new FakeSessions();
        var session = Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        var card = JobCards.Json("Three newsletters");
        source.Add(Alice, session,
            Entry(1, CopilotSessionEntryKind.ToolResult, card, "summarize"),
            Entry(2, CopilotSessionEntryKind.ToolResult, JobCards.Invalid, "summarize"),
            Entry(3, CopilotSessionEntryKind.ToolCall, card, "summarize"),
            Entry(4, CopilotSessionEntryKind.ToolResult, """{"type":"AdaptiveCard","version":"9.0","body":[]}""", "summarize"));
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        tab.Find(".activity-row").Click();

        var events = tab.FindAll(".copilot-session-event");
        var generated = events[0].QuerySelector(".copilot-tool-data--card .copilot-output")!;
        Assert.Equal("Generated by Copilot", generated.GetAttribute("aria-label"));
        Assert.Equal("Three newsletters", generated.QuerySelector(".adaptive-card h3")!.TextContent);
        // Without the pane's action dispatch the card can't run anything.
        Assert.True(generated.QuerySelector(".card-actions button")!.HasAttribute("disabled"));
        Assert.NotNull(events[0].QuerySelector("details.copilot-tool-data__source .tool-data__toggle"));
        // A rejected card, a tool call's arguments and an unsupported version stay as the JSON tree.
        Assert.All(events.Skip(1), entry =>
        {
            Assert.Null(entry.QuerySelector(".adaptive-card"));
            Assert.NotNull(entry.QuerySelector(".copilot-tool-data .tool-data__toggle"));
        });
        Assert.Empty(tab.FindAll(".copilot-tool-data b"));
    }

    [Fact]
    public async Task TruncatedJsonHidesRepeatedEscapedPaddingButLeavesOrdinaryPlainTextAlone()
    {
        var source = new FakeSessions();
        var session = Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        var escapes = string.Concat(Enumerable.Repeat(@"\u034F\u200B", 60));
        var plain = $"Literal example: {escapes}";
        source.Add(Alice, session,
            Entry(1, CopilotSessionEntryKind.ToolResult, $"[\"Preview{escapes}[TRUNCATED]", "search"),
            Entry(2, CopilotSessionEntryKind.ToolResult, plain, "search"));
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        tab.Find(".activity-row").Click();

        Assert.Equal("[\"Preview[TRUNCATED]", tab.Find(".tool-data__value").TextContent);
        Assert.Equal(plain, tab.Find(".tool-data__long-value pre").TextContent);
    }

    [Fact]
    public async Task LongKeysCanBeReadInFullWithoutInterpretingMarkup()
    {
        var source = new FakeSessions();
        var session = Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        var prefix = new string('a', 130);
        source.Add(Alice, session,
            Entry(1, CopilotSessionEntryKind.ToolCall, $$$"""{"{{{prefix}}}<em>scalar</em>":1,"{{{prefix}}}<em>object</em>":{}}""", "search"));
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        tab.Find(".activity-row").Click();

        var disclosures = tab.FindAll(".tool-data__key-disclosure");
        Assert.Equal(2, disclosures.Count);
        Assert.All(disclosures, disclosure => Assert.False(disclosure.HasAttribute("open")));
        Assert.Equal([$"\"{prefix}<em>scalar</em>\"", $"\"{prefix}<em>object</em>\""],
            disclosures.Select(disclosure => disclosure.QuerySelector("pre")!.TextContent));
        Assert.Empty(tab.FindAll(".copilot-tool-data em"));
    }

    [Fact]
    public async Task LargeToolArraysAndLongValuesStartCollapsed()
    {
        var source = new FakeSessions();
        var session = Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        var longValue = new string('a', 400);
        var payload = $"[\"{longValue}\",{string.Join(",", Enumerable.Range(1, 30))}]";
        source.Add(Alice, session, Entry(1, CopilotSessionEntryKind.ToolResult, payload, "search"));
        await using var ui = CreateContext(source, out _);
        ui.JSInterop.SetupVoid("Blazor._internal.domWrapper.focus", _ => true).SetVoidResult();
        var tab = Render(ui);

        tab.Find(".activity-row").Click();
        var array = tab.Find(".tool-data__toggle");
        Assert.Equal("false", array.GetAttribute("aria-expanded"));
        Assert.Empty(tab.FindAll(".tool-data__children"));

        array.Click();
        Assert.Equal(24, tab.FindAll(".tool-data__value").Count);
        var longText = tab.Find(".tool-data__long-value");
        Assert.False(longText.HasAttribute("open"));
        Assert.DoesNotContain(longValue, longText.QuerySelector("summary")!.TextContent);
        Assert.Equal($"\"{longValue}\"", longText.QuerySelector("pre")!.TextContent);
        tab.FindAll(".tool-data__toggle").Single(toggle => toggle.TextContent.Contains("Show more")).Click();
        Assert.Equal(30, tab.FindAll(".tool-data__value").Count);
        Assert.Equal("25", tab.Find(".tool-data__children > li[tabindex='-1'] .tool-data__value").TextContent);
        ui.JSInterop.VerifyInvoke("Blazor._internal.domWrapper.focus");
    }

    [Fact]
    public async Task DeepToolDataRendersOnlyExpandedLevels()
    {
        var source = new FakeSessions();
        var session = Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        var payload = new string('[', 80) + "42" + new string(']', 80);
        source.Add(Alice, session, Entry(1, CopilotSessionEntryKind.ToolResult, payload, "search"));
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        tab.Find(".activity-row").Click();
        Assert.Equal(2, tab.FindAll(".tool-data__toggle").Count);
        for (var i = 0; i < 79; i++)
        {
            tab.Find(".tool-data__toggle[aria-expanded=false]").Click();
        }

        Assert.Equal("42", tab.Find(".tool-data__value").TextContent);
    }

    [Fact]
    public async Task ActiveSessionsShowNewEventsAsTheyArrive()
    {
        // Arrange
        var (source, session) = LiveSession();
        await using var ui = CreateContext(source, out var clock);
        var tab = Render(ui);
        tab.Find(".activity-row").Click();
        source.Append(Alice, session.Id, Entry(2, CopilotSessionEntryKind.ToolCall, "{}", "list_messages"));

        // Act
        clock.Advance(TimeSpan.FromSeconds(2));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal(2, tab.FindAll(".copilot-session-event").Count));
    }

    [Fact]
    public async Task ActiveSessionsShowTheirFinalStatusWhenTheyEnd()
    {
        // Arrange
        var (source, session) = LiveSession();
        await using var ui = CreateContext(source, out var clock);
        var tab = Render(ui);
        tab.Find(".activity-row").Click();
        source.Append(Alice, session.Id, Entry(2, CopilotSessionEntryKind.ToolCall, "{}", "list_messages"));
        clock.Advance(TimeSpan.FromSeconds(2));
        tab.WaitForAssertion(() => Assert.Equal(2, tab.FindAll(".copilot-session-event").Count));
        source.Append(Alice, session.Id, Entry(3, CopilotSessionEntryKind.AssistantMessage, "All done"));
        source.Finish(Alice, session.Id, CopilotSessionState.Completed, Now);

        // Act
        clock.Advance(TimeSpan.FromSeconds(2));

        // Assert
        tab.WaitForAssertion(() => Assert.Equal("Completed", tab.DetailHeader().QuerySelector(".status-chip")!.TextContent));
        Assert.Equal(3, tab.FindAll(".copilot-session-event").Count);
    }

    [Fact]
    public async Task EndedSessionsStopUpdating()
    {
        // Arrange
        var (source, session) = LiveSession();
        await using var ui = CreateContext(source, out var clock);
        var tab = Render(ui);
        tab.Find(".activity-row").Click();
        source.Finish(Alice, session.Id, CopilotSessionState.Completed, Now);
        clock.Advance(TimeSpan.FromSeconds(2));
        tab.WaitForAssertion(() => Assert.Equal("Completed", tab.DetailHeader().QuerySelector(".status-chip")!.TextContent));
        var reads = source.Reads;

        // Act
        clock.Advance(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(reads, source.Reads);
    }

    [Theory]
    [InlineData(CopilotSessionState.Running)]
    [InlineData(CopilotSessionState.Completed)]
    public async Task ActiveAndFinishedSessionsOfferAJsonlDownload(CopilotSessionState status)
    {
        // Arrange
        var source = new FakeSessions();
        var session = Session("any", status, Now.AddMinutes(-2), status == CopilotSessionState.Running ? null : Now);
        source.Add(Alice, session, Entry(1, CopilotSessionEntryKind.UserMessage, "Hello"));
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        // Act
        tab.Find(".activity-row").Click();

        // Assert
        var download = tab.Find("[role=toolbar][aria-label='Session actions'] a.copilot-session-download");
        Assert.Equal("Download JSONL", download.TextContent);
        Assert.Equal($"/fake/sessions/{session.Id}.jsonl", download.GetAttribute("href"));
        Assert.True(download.HasAttribute("download"));
    }

    [Fact]
    public async Task LongOutputIsPaged()
    {
        var source = new FakeSessions();
        var session = Session("long", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        source.Add(Alice, session,
            [.. Enumerable.Range(1, CopilotSessionDetail.PageSize + 5).Select(i => Entry(i, CopilotSessionEntryKind.AssistantMessage, $"line {i}"))]);
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);
        tab.Find(".activity-row").Click();

        Assert.Equal(CopilotSessionDetail.PageSize, tab.FindAll(".copilot-session-event").Count);

        tab.Find("button.copilot-session-more").Click();

        Assert.Equal(CopilotSessionDetail.PageSize + 5, tab.FindAll(".copilot-session-event").Count);
        Assert.Equal($"line {CopilotSessionDetail.PageSize + 5}", tab.FindAll(".copilot-session-event pre")[^1].TextContent);
        Assert.Empty(tab.FindAll("button.copilot-session-more"));
    }

    [Fact]
    public async Task AnotherOwnersSessionIsNotFound()
    {
        // Arrange
        var source = new FakeSessions();
        var bobs = Session("bob", CopilotSessionState.Completed, Now.AddMinutes(-2), Now);
        source.Add(Bob, bobs, Entry(1, CopilotSessionEntryKind.UserMessage, "Bob's secret prompt"));
        await using var ui = CreateContext(source, out _);

        // Act
        var tab = ui.Render<AgentsTab>(parameters => parameters
            .Add(t => t.Context, new PaneViewContext([], null, default, default))
            .AddCascadingValue(new PaneNavigation(
                new PaneDestination(AgentsPaneView.PaneId, "sessions", ItemId: bobs.Id.ToString()), default)));

        // Assert
        Assert.Equal(PaneRegion.Detail, tab.RegionOf($"session-detail-{bobs.Id}"));
        Assert.Equal("Session not found.", tab.Find(SessionArticle + " [data-state=not-found]").TextContent.Trim());
        Assert.DoesNotContain("secret", tab.Markup);
        Assert.Empty(tab.FindAll(".activity-row"));
    }

    [Fact]
    public async Task ShowsThatSessionsAreLoading()
    {
        // Arrange
        await using var ui = CreateContext(new FakeSessions { Pending = new TaskCompletionSource() }, out _);

        // Act
        var tab = Render(ui);

        // Assert
        Assert.Equal("Loading agent sessions…", tab.Find("[data-state=activity-loading][role=status]").TextContent.Trim());
    }

    [Fact]
    public async Task ShowsAnEmptyStateAndNoSelectionOnceNoSessionsLoad()
    {
        // Arrange
        var source = new FakeSessions { Pending = new TaskCompletionSource() };
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        // Act
        source.Pending.SetResult();

        // Assert
        tab.WaitForAssertion(() => Assert.StartsWith("No agent activity yet.", tab.Find("[data-state=no-activity]").TextContent.Trim()));
        Assert.Empty(tab.FindAll("[data-state=activity-loading]"));
        Assert.Equal(PaneRegion.Detail, tab.RegionOf("activity-detail"));
        Assert.NotNull(tab.Find("[data-state=no-selection]"));
    }

    [Fact]
    public async Task ShowsAnErrorWhenSessionsCannotLoad()
    {
        // Arrange
        await using var ui = CreateContext(new FakeSessions { Failure = new TimeoutException() }, out _);

        // Act
        var failed = Render(ui);

        // Assert
        Assert.Equal("Agent sessions are temporarily unavailable.",
            failed.Find("[data-state=sessions-load-failed][role=alert] p").TextContent.Trim());
        Assert.Empty(failed.FindAll("[data-state=no-activity]"));
    }

    [Fact]
    public async Task ASessionThatFailsToLoadOffersARetry()
    {
        // Arrange
        var source = HelloSession();
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);
        source.ReadFailure = new TimeoutException();

        // Act
        tab.Find(".activity-row").Click();

        // Assert
        Assert.Equal("This session can't be loaded right now.", tab.Find(SessionArticle + " [data-state=load-failed] p").TextContent.Trim());
    }

    [Fact]
    public async Task RetryingASessionThatFailedToLoadShowsItsEvents()
    {
        // Arrange
        var source = HelloSession();
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);
        source.ReadFailure = new TimeoutException();
        tab.Find(".activity-row").Click();
        source.ReadFailure = null;

        // Act
        tab.Find(SessionArticle + " [data-state=load-failed] button").Click();

        // Assert
        Assert.Single(tab.FindAll(".copilot-session-event"));
    }

    [Fact]
    public async Task RefreshesTheListWhenTheDashboardJobsChange()
    {
        var source = new FakeSessions();
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);
        Assert.Equal(1, source.Lists);

        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext([], null, default, default)));
        Assert.Equal(1, source.Lists);

        source.Add(Alice, Session("new", CopilotSessionState.Running, Now));
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext(
            [new WorkItemProgress("job-new", "test", "Job new", WorkItemStatus.Running, 0, "", Now, [], [])], null, default, default)));

        Assert.Equal(2, source.Lists);
        Assert.Single(tab.FindAll(".activity-row"));

        // An unchanged running job doesn't refresh on render; its job watch does.
        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext(
            [new WorkItemProgress("job-new", "test", "Job new", WorkItemStatus.Running, 0, "", Now, [], [])], null, default, default)));
        Assert.Equal(2, source.Lists);
    }

    [Fact]
    public async Task AnOlderListResponseDoesNotReplaceANewerOne()
    {
        var source = new FakeSessions();
        var session = Session("live", CopilotSessionState.Running, Now.AddMinutes(-1));
        source.Add(Alice, session);
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);

        var older = source.Gate(2);
        tab.Render(parameters => parameters.Add(t => t.Context, Jobs(WorkItemStatus.Running)));
        source.Finish(Alice, session.Id, CopilotSessionState.Completed, Now);
        tab.Render(parameters => parameters.Add(t => t.Context, Jobs(WorkItemStatus.Completed)));
        Assert.Equal("Completed", tab.Find(".activity-row .status-chip").TextContent);

        older.SetResult();

        tab.WaitForAssertion(() => Assert.Equal(3, source.Lists));
        Assert.Equal("Completed", tab.Find(".activity-row .status-chip").TextContent);
    }

    [Fact]
    public async Task ANewDestinationSelectsItsSessionWithoutOverridingLaterSelections()
    {
        var source = new FakeSessions();
        var first = Session("first", CopilotSessionState.Completed, Now.AddMinutes(-9), Now.AddMinutes(-8));
        var second = Session("second", CopilotSessionState.Completed, Now.AddMinutes(-5), Now.AddMinutes(-4));
        source.Add(Alice, first, Entry(1, CopilotSessionEntryKind.UserMessage, "First prompt"));
        source.Add(Alice, second, Entry(1, CopilotSessionEntryKind.UserMessage, "Second prompt"));
        await using var ui = CreateContext(source, out _);
        var host = ui.Render<CascadingValue<PaneNavigation>>(parameters => Host(parameters, Destination(first), new([], null, default, default)));
        Assert.Equal("First prompt", host.Find(".copilot-session-event pre").TextContent);

        host.Render(parameters => Host(parameters, Destination(second), new([], null, default, default)));
        Assert.Equal("Second prompt", host.Find(".copilot-session-event pre").TextContent);

        host.FindAll(".activity-row").Single(row => row.TextContent.Contains("Job first")).Click();
        host.Render(parameters => Host(parameters, Destination(second), Jobs(WorkItemStatus.Completed)));
        Assert.Equal("First prompt", host.Find(".copilot-session-event pre").TextContent);
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheListAndTheSelectedSessionsOutput()
    {
        // Arrange
        var source = HelloSession();
        await using var ui = CreateContext(source, out _);
        var tab = Render(ui);
        tab.Find(".activity-row").Click();
        var reads = source.Reads;
        source.Failure = new TimeoutException();

        // Act
        tab.Render(parameters => parameters.Add(t => t.Context, Jobs(WorkItemStatus.Completed)));

        // Assert
        Assert.Equal(PaneRegion.Top, tab.RegionOf("sessions-load-failed"));
        Assert.Equal("Couldn't refresh agent sessions. Showing the last loaded sessions.",
            tab.Find("[data-state=sessions-load-failed] p").TextContent.Trim());
        Assert.Equal(PaneRegion.Main, tab.RegionOf("activity-list"));
        Assert.Equal("true", tab.Find(".activity-row").GetAttribute("aria-current"));
        Assert.Equal("Hello", tab.Find(".copilot-session-event pre").TextContent);
        Assert.Equal(reads, source.Reads);
    }

    private const string FlagsToggle = ".tool-data__children > li > .tool-data__toggle";

    // Until a session loads, its detail is the pane's own article rather than the shared detail.
    private const string SessionArticle = "article[aria-label='Agent session']";

    private static FakeSessions DoneAndFailedSessions()
    {
        var source = new FakeSessions();
        source.Add(Alice, Session("done", CopilotSessionState.Completed, Now.AddMinutes(-5), Now));
        source.Add(Alice, Session("failed", CopilotSessionState.Failed, Now.AddMinutes(-3), Now));
        return source;
    }

    private static FakeSessions EventsSource()
    {
        var source = new FakeSessions();
        source.Add(Alice, Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now),
            Entry(1, CopilotSessionEntryKind.UserMessage, "<script>alert('x')</script> **bold**"),
            Entry(2, CopilotSessionEntryKind.ToolCall, """{"<em>query</em>":"<img src=https://example.test/x.png>","limit":2,"flags":[true,null]}""", "search"),
            Entry(3, CopilotSessionEntryKind.ToolResult, "[]", "search"),
            Entry(4, CopilotSessionEntryKind.ToolFailed, "tool_timeout", "search"),
            Entry(5, CopilotSessionEntryKind.AssistantMessage, "[link](javascript:alert(1)) done"),
            Entry(6, CopilotSessionEntryKind.RunFailed, "agent_error"),
            new CopilotSessionEntry(7, CopilotSessionEntryKind.AssistantMessage, Now, Readable: false));
        return source;
    }

    private static (FakeSessions Source, CopilotSessionSummary Session) LiveSession()
    {
        var source = new FakeSessions();
        var session = Session("live", CopilotSessionState.Running, Now.AddMinutes(-1));
        source.Add(Alice, session, Entry(1, CopilotSessionEntryKind.UserMessage, "Summarize"));
        return (source, session);
    }

    private static FakeSessions HelloSession()
    {
        var source = new FakeSessions();
        source.Add(Alice, Session("done", CopilotSessionState.Completed, Now.AddMinutes(-2), Now),
            Entry(1, CopilotSessionEntryKind.UserMessage, "Hello"));
        return source;
    }

    private static void Host(ComponentParameterCollectionBuilder<CascadingValue<PaneNavigation>> parameters, PaneNavigation navigation,
        PaneViewContext context) =>
        parameters.Add(c => c.Value, navigation).AddChildContent<AgentsTab>(tab => tab
            .Add(t => t.Title, "Agents").Add(t => t.Context, context));

    private static PaneNavigation Destination(CopilotSessionSummary session) =>
        new(new PaneDestination(AgentsPaneView.PaneId, "sessions", ItemId: session.Id.ToString()), default);

    private static PaneViewContext Jobs(WorkItemStatus status) =>
        new([new WorkItemProgress("job-live", "test", "Job live", status, 0, "", Now, [], [])], null, default, default);

    private static string Normalize(string text) => string.Join(' ', text.Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries));

    private static CopilotSessionSummary Session(string job, CopilotSessionState status, DateTimeOffset started, DateTimeOffset? ended = null) =>
        new(Guid.NewGuid(), $"job-{job}", $"Job {job}", MailJobKinds.SummarizeMessages, 1, "summarizer", "test-model", status, started, ended);

    private static CopilotSessionEntry Entry(long sequence, CopilotSessionEntryKind kind, string text, string? tool = null) =>
        new(sequence, kind, Now, tool, text);

    [Fact]
    public async Task JobChangesReloadSessionsOnlyWhileAJobIsRunning()
    {
        var source = new FakeSessions();
        var changes = new FakeOwnerChanges(Alice);
        await using var ui = CreateContext(source, out _);
        ui.Services.AddSingleton<IOwnerChanges>(changes);
        ui.AddCurrentUser();
        var running = new WorkItemProgress("job", "mail", "Classify", WorkItemStatus.Running, 10, "Running", Now, [], []);
        var tab = ui.Render<AgentsTab>(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([running], null, default, default, OwnerId: Alice)));
        tab.WaitForAssertion(() => Assert.Equal(1, source.Lists));

        // A running job's session can start without a progress update, so a job change or poll reloads.
        await tab.InvokeAsync(() => changes.Publish(Alice, ChangeTopic.Jobs));
        tab.WaitForAssertion(() => Assert.Equal(2, source.Lists));

        tab.Render(parameters => parameters.Add(t => t.Context, new PaneViewContext(
            [running with { Status = WorkItemStatus.Completed }], null, default, default, OwnerId: Alice)));
        tab.WaitForAssertion(() => Assert.Equal(3, source.Lists));
        await tab.InvokeAsync(() => changes.Publish(Alice, ChangeTopic.Jobs));
        Assert.Equal(3, source.Lists);
    }

    private static BunitContext CreateContext(FakeSessions source, out FakeTimeProvider clock)
    {
        clock = new FakeTimeProvider(Now);
        var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton<ICopilotSessionsPaneSource>(source);
        ui.Services.AddSingleton<IPaneFailures, FakeFailures>();
        ui.Services.AddSingleton<TimeProvider>(clock);
        ui.Services.AddLogging();
        ui.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, Alice.ToString()));
        ui.AddCurrentUser(Alice);
        return ui;
    }

    private static IRenderedComponent<AgentsTab> Render(BunitContext ui) =>
        ui.Render<AgentsTab>(parameters => parameters
            .Add(t => t.Title, "Agents")
            .Add(t => t.Context, new PaneViewContext([], null, default, default)));

    private sealed class FakeFailures : IPaneFailures
    {
        public bool IsTransient(Exception exception) => exception is TimeoutException;
        public bool IsSavedDataUnavailable(Exception exception) => false;
    }

    private sealed class FakeSessions : ICopilotSessionsPaneSource
    {
        private readonly Dictionary<Guid, (Guid Owner, CopilotSessionSummary Session, List<CopilotSessionEntry> Entries)> _sessions = [];

        private readonly Dictionary<int, TaskCompletionSource> _gates = [];

        public TaskCompletionSource? Pending { get; init; }

        /// <summary>Holds the response of list call <paramref name="call"/> until the returned source completes.</summary>
        public TaskCompletionSource Gate(int call) => _gates[call] = new TaskCompletionSource();
        public Exception? Failure { get; set; }
        public Exception? ReadFailure { get; set; }
        /// <summary>The signed-in user the real source is scoped to.</summary>
        public Guid CurrentUser { get; init; } = Alice;
        public int Lists { get; private set; }
        public int Reads { get; private set; }

        public string DownloadUrl(Guid sessionId) => $"/fake/sessions/{sessionId}.jsonl";

        public void Add(Guid owner, CopilotSessionSummary session, params CopilotSessionEntry[] entries) =>
            _sessions[session.Id] = (owner, session, [.. entries]);

        public void Append(Guid owner, Guid id, CopilotSessionEntry entry) => _sessions[id].Entries.Add(entry);

        public void Finish(Guid owner, Guid id, CopilotSessionState status, DateTimeOffset ended) =>
            _sessions[id] = _sessions[id] with { Session = _sessions[id].Session with { Status = status, EndedAt = ended } };

        public async Task<IReadOnlyList<CopilotSessionSummary>> ListAsync(CancellationToken ct)
        {
            var call = ++Lists;
            CopilotSessionSummary[] snapshot = [.. _sessions.Values.Where(s => s.Owner == CurrentUser).Select(s => s.Session)];
            if (Pending is not null)
            {
                await Pending.Task;
            }

            if (_gates.TryGetValue(call, out var gate))
            {
                await gate.Task;
            }

            return Failure is not null ? throw Failure : snapshot;
        }

        public Task<CopilotSessionEventPage?> ReadAsync(Guid sessionId, long afterSequence, int limit, CancellationToken ct)
        {
            Reads++;
            if (ReadFailure is not null)
            {
                return Task.FromException<CopilotSessionEventPage?>(ReadFailure);
            }

            if (!_sessions.TryGetValue(sessionId, out var found) || found.Owner != CurrentUser)
            {
                return Task.FromResult<CopilotSessionEventPage?>(null);
            }

            var after = found.Entries.Where(e => e.Sequence > afterSequence).ToArray();
            return Task.FromResult<CopilotSessionEventPage?>(new(found.Session, [.. after.Take(limit)], after.Length > limit));
        }
    }
}
