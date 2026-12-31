using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Services;
using TayOs.Ai;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class CopilotSessionExportTests
{
    private const string Secret = "SyntheticOpaqueToken321";
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly DateTimeOffset Started = new(2026, 12, 18, 12, 3, 4, TimeSpan.Zero);

    [Fact]
    public async Task TheOwnerDownloadsMetadataThenEveryRedactedEventInOrder()
    {
        // Arrange
        var store = new FakeStore();
        var session = store.Add(Alice, CopilotSessionStatus.Completed);
        store.Append(session, CopilotSessionEventType.UserMessage,
            new JsonObject { ["text"] = $"Summarize alice@example.test. Authorization: Bearer {Secret}" });
        store.Append(session, CopilotSessionEventType.ToolCall,
            new JsonObject { ["tool"] = "count", ["arguments"] = new JsonObject { ["api_key"] = Secret, ["n"] = 2 } });
        // More events than one store page, so the export reads several pages.
        for (var i = 0; i < CopilotSessionExport.PageSize + 2; i++)
        {
            store.Append(session, CopilotSessionEventType.AssistantMessage, new JsonObject { ["text"] = $"Reply {i}" });
        }
        store.AppendUnreadable(session, CopilotSessionEventType.AssistantMessage);
        await using var app = await StartAsync(store);
        using var client = await SignInAsync(app, Alice);

        // Act
        using var response = await client.GetAsync(CopilotSessionExport.Url(session));

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal($"copilot-session-{session:D}-20261218T120304Z.jsonl", response.Content.Headers.ContentDisposition?.FileName);
        var body = await response.Content.ReadAsStringAsync();
        Assert.EndsWith("\n", body);
        var lines = body.TrimEnd('\n').Split('\n').Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
        Assert.Equal(CopilotSessionExport.PageSize + 6, lines.Length);

        var meta = lines[0];
        Assert.Equal(("session", session.ToString(), "Completed", "synthetic-agent", 1),
            ((string?)meta["type"], (string?)meta["id"], (string?)meta["status"], (string?)meta["agent"], (int)meta["attempt"]!));
        Assert.Equal(Started, meta["startedAt"]!.GetValue<DateTimeOffset>());

        var events = lines[1..];
        Assert.All(events, e => Assert.Equal("event", (string?)e["type"]));
        Assert.Equal(Enumerable.Range(1, events.Length).Select(i => (long)i), events.Select(e => (long)e["sequence"]!));
        Assert.Equal(["UserMessage", "ToolCall", "AssistantMessage"], events.Take(3).Select(e => (string?)e["eventType"]));
        Assert.Contains("[REDACTED]", (string?)events[0]["payload"]!["text"]);
        Assert.Equal("[REDACTED]", (string?)events[1]["payload"]!["arguments"]!["api_key"]);
        Assert.Equal($"Reply {CopilotSessionExport.PageSize + 1}", (string?)events[^2]["payload"]!["text"]);
        Assert.Null(events[^1]["payload"]);
        Assert.DoesNotContain(Secret, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnActiveSessionExportsTheEventsRecordedSoFar()
    {
        // Arrange
        var store = new FakeStore();
        var session = store.Add(Alice, CopilotSessionStatus.Running);
        store.Append(session, CopilotSessionEventType.UserMessage, new JsonObject { ["text"] = "Still working" });
        await using var app = await StartAsync(store);
        using var client = await SignInAsync(app, Alice);

        // Act
        var body = await client.GetStringAsync(CopilotSessionExport.Url(session));

        // Assert
        var lines = body.TrimEnd('\n').Split('\n');
        Assert.Equal(2, lines.Length);
        var meta = JsonNode.Parse(lines[0])!;
        Assert.Equal(("Running", JsonValueKind.Null), ((string?)meta["status"], meta["endedAt"]?.GetValueKind() ?? JsonValueKind.Null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnotherOwnersOrAnUnknownSessionIsNotFound(bool belongsToBob)
    {
        // Arrange
        var store = new FakeStore();
        var bobs = store.Add(Bob, CopilotSessionStatus.Completed);
        store.Append(bobs, CopilotSessionEventType.UserMessage, new JsonObject { ["text"] = "Bob's prompt" });
        await using var app = await StartAsync(store);
        using var client = await SignInAsync(app, Alice);
        var id = belongsToBob ? bobs : Guid.NewGuid();

        // Act
        using var response = await client.GetAsync(CopilotSessionExport.Url(id));

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.DoesNotContain("Bob's prompt", await response.Content.ReadAsStringAsync());
        Assert.Empty(store.EventReads);
    }

    [Fact]
    public async Task AnonymousRequestsAreRejected()
    {
        // Arrange
        var store = new FakeStore();
        var session = store.Add(Alice, CopilotSessionStatus.Completed);
        await using var app = await StartAsync(store);
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync(CopilotSessionExport.Url(session));

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(store.SessionReads);
    }

    [Fact]
    public async Task AnAuthorizedRequestWithoutAnOpenedUserIsRejected()
    {
        // Arrange
        var store = new FakeStore();
        var session = store.Add(Alice, CopilotSessionStatus.Completed);
        await using var app = await StartAsync(store, openUser: false);
        using var client = await SignInAsync(app, Alice);

        // Act
        using var response = await client.GetAsync(CopilotSessionExport.Url(session));

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(store.SessionReads);
    }

    private const string OwnerPolicy = "synthetic-owner";
    private const string OwnerClaim = "synthetic_owner";

    private static async Task<WebApplication> StartAsync(FakeStore store, bool openUser = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            });
        builder.Services.AddAuthorizationBuilder().AddPolicy(OwnerPolicy,
            policy => policy.RequireAuthenticatedUser().RequireClaim(OwnerClaim));
        var app = builder.Build();
        app.UseAuthentication();
        // Stands in for the host opening the signed-in owner's user, with the session reader the AI link adds.
        app.Use(async (context, next) =>
        {
            if (openUser && Guid.TryParse(context.User.FindFirst(OwnerClaim)?.Value, out var owner))
            {
                context.Features.Set<ITayOsUser>(store.Open(owner));
            }
            await next(context);
        });
        app.UseAuthorization();
        app.MapCopilotSessionExport(OwnerPolicy);
        app.MapGet("/test/sign-in/{owner:guid}", (Guid owner, HttpContext context) => context.SignInAsync(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(OwnerClaim, owner.ToString())],
                CookieAuthenticationDefaults.AuthenticationScheme))));
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpClient> SignInAsync(WebApplication app, Guid owner)
    {
        var client = app.GetTestClient();
        using var signIn = await client.GetAsync($"/test/sign-in/{owner}");
        signIn.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("Cookie",
            string.Join("; ", signIn.Headers.GetValues("Set-Cookie").Select(cookie => cookie.Split(';')[0])));
        return client;
    }

    /// <summary>Stores payloads the way the journal does: validated and redacted before they're saved.</summary>
    private sealed class FakeStore
    {
        private readonly Dictionary<Guid, (Guid Owner, CopilotSessionView View, List<CopilotSessionEventView> Events)> _sessions = [];

        public List<Guid> SessionReads { get; } = [];
        public List<Guid> EventReads { get; } = [];

        public Guid Add(Guid owner, CopilotSessionStatus status)
        {
            var id = Guid.NewGuid();
            _sessions[id] = (owner, new CopilotSessionView(id, Guid.NewGuid(), 1, "synthetic-agent", null, status, Started,
                status == CopilotSessionStatus.Running ? null : Started.AddMinutes(1)), []);
            return id;
        }

        public void Append(Guid session, CopilotSessionEventType type, JsonObject payload)
        {
            var events = _sessions[session].Events;
            events.Add(new(events.Count + 1, type, Started.AddSeconds(events.Count), CopilotSessionPayloads.Sanitize(type, payload)));
        }

        public void AppendUnreadable(Guid session, CopilotSessionEventType type)
        {
            var events = _sessions[session].Events;
            events.Add(new(events.Count + 1, type, Started.AddSeconds(events.Count), null));
        }

        public ITayOsUser Open(Guid owner)
        {
            var features = new FeatureCollection();
            features.Set<ICopilotSessionReader>(new Scoped(this, owner));
            return new User(owner, features);
        }

        private Task<CopilotSessionView?> GetAsync(Guid ownerId, Guid sessionId)
        {
            SessionReads.Add(sessionId);
            return Task.FromResult(_sessions.TryGetValue(sessionId, out var s) && s.Owner == ownerId ? s.View : null);
        }

        private Task<IReadOnlyList<CopilotSessionEventView>> ReadEventsAsync(Guid ownerId, Guid sessionId, long afterSequence, int limit)
        {
            EventReads.Add(sessionId);
            IReadOnlyList<CopilotSessionEventView> page = _sessions.TryGetValue(sessionId, out var s) && s.Owner == ownerId
                ? [.. s.Events.Where(e => e.Sequence > afterSequence).Take(Math.Clamp(limit, 0, CopilotSessionStore.MaxPage))]
                : [];
            return Task.FromResult(page);
        }

        /// <summary>The store as the signed-in owner's user sees it.</summary>
        private sealed class Scoped(FakeStore store, Guid owner) : ICopilotSessionStore
        {
            public Task<CopilotSessionView?> GetAsync(Guid sessionId, CancellationToken ct) => store.GetAsync(owner, sessionId);

            public Task<IReadOnlyList<CopilotSessionEventView>> ReadEventsAsync(Guid sessionId, long afterSequence, int limit,
                CancellationToken ct) => store.ReadEventsAsync(owner, sessionId, afterSequence, limit);

            public Task<Guid> StartAsync(Guid jobId, int attempt, string agent, string? model, CancellationToken ct) =>
                throw new NotSupportedException();

            public Task<bool> AppendAsync(Guid sessionId, long sequence, CopilotSessionEventType type, JsonObject payload,
                CancellationToken ct) => throw new NotSupportedException();

            public Task<IReadOnlyList<CopilotSessionView>> ListAsync(int limit, CancellationToken ct) =>
                throw new NotSupportedException();
        }
    }

    private sealed record User(Guid Id, IFeatureCollection Features) : ITayOsUser
    {
        public IChangeToken ChangeToken => new CancellationChangeToken(CancellationToken.None);
    }
}
