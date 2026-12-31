using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class OwnerCircuitFilterTests
{
    [Theory]
    [InlineData("matching", true)]
    [InlineData("different owner", false)]
    [InlineData("different session", false)]
    [InlineData("duplicate session", false)]
    [InlineData("missing session", false)]
    [InlineData("expired session", false)]
    public async Task OnlyTheOriginalLiveOwnerSessionCanInvokeACircuit(string scenario, bool allowed)
    {
        // Arrange
        var time = new FakeTimeProvider();
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), time);
        var owner = Guid.NewGuid();
        var ticket = OwnerSessionsTests.Ticket(owner);
        var sessionId = await sessions.StoreAsync(ticket);
        var binding = new OwnerCircuitIdentity(owner, sessionId);
        var caller = OwnerSessionsTests.Ticket(scenario == "different owner" ? Guid.NewGuid() : owner);
        var session = new Claim(OwnerSessions.SessionClaimType, scenario == "different session" ? "other-session" : sessionId);
        var identity = (ClaimsIdentity)caller.Principal.Identity!;
        if (scenario != "missing session")
            identity.AddClaim(session);
        if (scenario == "duplicate session")
            identity.AddClaim(session);
        if (scenario == "expired session")
            time.Advance(OidcSignIn.SessionLifetime);

        // Act
        var canInvoke = binding.IsActiveFor(caller.Principal, sessions);

        // Assert
        Assert.Equal(allowed, canInvoke);
    }

    [Theory]
    [InlineData("other session")]
    [InlineData("own session")]
    [InlineData("changed session")]
    public async Task OnlyTheOriginalSessionCanResumeItsOwnCircuit(string scenario)
    {
        // Arrange
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), new FakeTimeProvider());
        var owner = Guid.NewGuid();
        var ticket = OwnerSessionsTests.Ticket(owner);
        var firstSession = await sessions.StoreAsync(ticket);
        var secondTicket = OwnerSessionsTests.Ticket(owner);
        var secondSession = await sessions.StoreAsync(secondTicket);
        sessions.RegisterCircuit("other-circuit", owner, firstSession, "connection-1");
        sessions.RegisterCircuit("owned-circuit", owner, secondSession, "connection-2");

        var filter = new OwnerCircuitFilter(sessions);
        var caller = Substitute.For<HubCallerContext>();
        caller.ConnectionId.Returns("connection-2");
        caller.User.Returns(secondTicket.Principal);
        caller.Items.Returns(new Dictionary<object, object?>());
        using var services = new ServiceCollection().BuildServiceProvider();
        using var hub = new TestHub();
        await filter.OnConnectedAsync(new HubLifetimeContext(caller, services, hub), _ => Task.CompletedTask);
        var resume = typeof(TestHub).GetMethod(nameof(TestHub.ResumeCircuit))!;
        var invocation = new HubInvocationContext(caller, services, hub, resume,
            [scenario == "other session" ? "other-circuit" : "owned-circuit"]);
        if (scenario == "changed session")
            caller.User.Returns(ticket.Principal);
        var dispatched = 0;
        object? result = null;

        // Act
        var error = await Record.ExceptionAsync(async () =>
        {
            result = await filter.InvokeMethodAsync(invocation, _ =>
            {
                dispatched++;
                return ValueTask.FromResult<object?>("replacement-circuit");
            });
        });

        // Assert
        if (scenario == "changed session")
        {
            Assert.IsType<HubException>(error);
            caller.Received(1).Abort();
        }
        else
        {
            Assert.Null(error);
        }
        var allowed = scenario == "own session";
        Assert.Equal(allowed ? "replacement-circuit" : null, result);
        Assert.Equal(allowed ? 1 : 0, dispatched);
        if (allowed)
        {
            Assert.False(sessions.OwnsCircuit("owned-circuit", owner, secondSession));
            Assert.True(sessions.OwnsCircuit("replacement-circuit", owner, secondSession));
        }
    }

    [Theory]
    [InlineData("application/x-www-form-urlencoded", null)]
    [InlineData("multipart/form-data; boundary=taylor", "--taylor\r\nContent-Disposition: form-data; name=\"circuitId\"\r\n\r\nunterminated")]
    [InlineData("application/x-www-form-urlencoded", "other=1")]
    [InlineData("application/x-www-form-urlencoded", "circuitId=a&circuitId=b")]
    [InlineData("application/x-www-form-urlencoded", "circuitId=")]
    public async Task MalformedCircuitDisconnectFormsAreBadRequests(string contentType, string? body)
    {
        // Arrange
        // More fields than FormOptions.ValueCountLimit exercises form reader errors.
        body ??= string.Join('&', Enumerable.Range(0, 1100).Select(i => $"f{i}=1"));
        using var requestBody = new MemoryStream(Encoding.UTF8.GetBytes(body));
        var context = FormRequest(contentType, requestBody);

        // Act
        await OwnerCircuitFilter.AuthorizeDisconnectAsync(context, _ => throw new InvalidOperationException("Unexpected dispatch."));

        // Assert
        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Theory]
    [InlineData("owned", true)]
    [InlineData("other session", false)]
    [InlineData("other owner", false)]
    [InlineData("unknown circuit", false)]
    public async Task OnlyTheOwningSessionCanDispatchDisconnect(string scenario, bool allowed)
    {
        // Arrange
        var owner = Guid.NewGuid();
        var sessions = new OwnerSessions(Options.Create(new CircuitOptions()), new FakeTimeProvider());
        var ticket = OwnerSessionsTests.Ticket(owner);
        var session = await sessions.StoreAsync(ticket);
        sessions.RegisterCircuit("synthetic-circuit", owner, session, "synthetic-connection");
        if (scenario is "other session" or "other owner")
        {
            ticket = OwnerSessionsTests.Ticket(scenario == "other owner" ? Guid.NewGuid() : owner);
            await sessions.StoreAsync(ticket);
        }

        using var services = new ServiceCollection().AddSingleton(sessions).BuildServiceProvider();
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(
            scenario == "unknown circuit" ? "circuitId=unknown" : "circuitId=synthetic-circuit"));
        var context = FormRequest("application/x-www-form-urlencoded", body);
        context.RequestServices = services;
        context.User = ticket.Principal;
        var reached = false;

        // Act
        await OwnerCircuitFilter.AuthorizeDisconnectAsync(context, _ => { reached = true; return Task.CompletedTask; });

        // Assert
        Assert.Equal(allowed, reached);
        Assert.Equal(allowed ? StatusCodes.Status200OK : StatusCodes.Status404NotFound, context.Response.StatusCode);
    }

    private static DefaultHttpContext FormRequest(string contentType, Stream body)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/_blazor/disconnect";
        context.Request.ContentType = contentType;
        context.Request.Body = body;
        return context;
    }

    private sealed class TestHub : Hub
    {
        public string ResumeCircuit(string circuitId) => circuitId;
    }
}
