using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class ModuleAgentReadToolTests
{
    [Fact]
    public async Task ARegisteredToolReadsThroughTheSuppliedHandlerResolverWithoutAContainer()
    {
        // Arrange
        const string id = "test.echo";
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddAgentTool<EchoHandler, AgentOwnerResource, EchoInput, EchoOutput>(
            id, "Echo a value", input => input.Value.Length > 0, output => output.Value.Length > 0);
        var registration = (AgentToolRegistration)builder.Services.Single(service =>
            service.ServiceType == typeof(AgentToolRegistration) && Equals(service.ServiceKey, id)).KeyedImplementationInstance!;
        var resolver = Substitute.For<IAgentToolHandlerResolver>();
        resolver.Resolve<EchoHandler, AgentOwnerResource, EchoInput, EchoOutput>().Returns(new EchoHandler());
        var user = TestUsers.Features(Guid.NewGuid());
        var arguments = JsonSerializer.SerializeToElement(new { value = "selected" });

        // Act
        var result = await registration.ReadAsync(resolver, user, new AgentOwnerResource(), arguments, default);

        // Assert
        Assert.Equal("selected", result.GetProperty("value").GetString());
        Assert.Equal(user.Id, result.GetProperty("owner").GetGuid());
    }

    private sealed record EchoInput(string Value);
    private sealed record EchoOutput(Guid Owner, string Value);

    private sealed class EchoHandler : IAgentToolHandler<AgentOwnerResource, EchoInput, EchoOutput>
    {
        public Task<EchoOutput> ReadAsync(AgentToolContext<AgentOwnerResource> context, EchoInput input, CancellationToken ct) =>
            Task.FromResult(new EchoOutput(context.User.Id, input.Value));
    }

    [Fact]
    public async Task AccountToolScopesResolveGrantsForTheHandedUserWithoutAmbientRegistration()
    {
        // Arrange
        var user = TestUsers.Features(Guid.NewGuid());
        var mailRevision = Guid.NewGuid();
        var calendarRevision = Guid.NewGuid();
        var selectionRevision = Guid.NewGuid();
        var grants = Substitute.For<IUserAccountGrants>();
        grants.ReadRevisionAsync<IInboxChangesFeature>("inbox", Arg.Any<CancellationToken>()).Returns(mailRevision);
        grants.ReadRevisionAsync<ICalendarReadFeature>("calendar", Arg.Any<CancellationToken>()).Returns(calendarRevision);
        user.Features.Set(grants);
        var agenda = Substitute.For<ICalendarAgenda>();
        agenda.ReadIncludedCalendarAsync("calendar", "primary", Arg.Any<CancellationToken>())
            .Returns(new CalendarReadSelection(new("primary", "Selected", []), selectionRevision));

        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddMail().AddCalendar();
        builder.Services.AddLogging();
        builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton(Substitute.For<ISharedCache>());
        builder.Services.AddSingleton(Substitute.For<IOwnerChangePublisher>());
        builder.Services.AddSingleton(Substitute.For<IJobStateStore>());
        builder.Services.AddSingleton(Substitute.For<IConnectedAccountState>());
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();
        var ambientUser = scope.ServiceProvider.GetService<ITayOsUser>();
        await user.AddLinkedFeaturesAsync(scope.ServiceProvider);
        user.Features.Set(agenda);
        user.SetAccountAgentToolScope<ICalendarReadFeature>("Account agenda", "Agenda account", "Connect an agenda account.");

        var mail = (AgentToolScopeProvider<AgentAccountResource>)user.GetAgentToolScope(typeof(AgentAccountResource))!;
        var calendar = (AgentToolScopeProvider<AgentCalendarResource>)user.GetAgentToolScope(typeof(AgentCalendarResource))!;
        var accountFeature = (AgentToolScopeProvider<AgentAccountResource<ICalendarReadFeature>>)
            user.GetAgentToolScope(typeof(AgentAccountResource<ICalendarReadFeature>))!;
        var calendarSource = new AgentCalendarResource("calendar", "primary");

        // Act
        var resolutions = await Task.WhenAll(
            mail.ResolveResourceAsync(user.Id, "inbox", default),
            calendar.ResolveResourceAsync(user.Id, JsonSerializer.Serialize(calendarSource), default),
            accountFeature.ResolveResourceAsync(user.Id, "calendar", default));

        // Assert
        Assert.Null(ambientUser);
        Assert.Equal(new AgentToolResourceGrant<AgentToolResource>(new AgentAccountResource("inbox"), mailRevision), resolutions[0]);
        Assert.Equal(new AgentToolResourceGrant<AgentToolResource>(calendarSource, calendarRevision)
            { SelectionRevision = selectionRevision }, resolutions[1]);
        Assert.Equal(new AgentToolResourceGrant<AgentToolResource>(
            new AgentAccountResource<ICalendarReadFeature>("calendar", calendarRevision), calendarRevision), resolutions[2]);
    }

    [Fact]
    public async Task MailToolBoundsTheProviderReadAndTrimsEveryExcerpt()
    {
        // Arrange
        var mail = Substitute.For<IMailContentSource>();
        var when = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        mail.ReadMessagesAsync("selected", 2, Arg.Any<CancellationToken>()).Returns(
            Enumerable.Range(1, 8).Select(i => new MailContent($"message-{i}", "sender", new('s', 200), new('x', 900))
                { ReceivedAt = when }).ToArray());
        using var services = MailToolServices();
        using var scope = services.CreateScope();
        var user = TestUsers.Features(Guid.NewGuid());
        var reads = Substitute.For<IUserMail>();
        reads.Content.Returns(mail);
        user.Features.Set(reads);
        var tool = scope.ServiceProvider.GetRequiredKeyedService<AgentToolRegistration>("tayos.mail");

        // Act
        var result = await tool.ReadAsync(scope.ServiceProvider.GetRequiredService<IAgentToolHandlerResolver>(), user, new AgentAccountResource("selected"),
            JsonSerializer.SerializeToElement(new { limit = 2 }), default);

        // Assert
        var items = result.GetProperty("untrustedSourceItems").EnumerateArray().ToArray();
        Assert.Equal(["message-1", "message-2"], items.Select(item => item.GetProperty("reference").GetString()));
        Assert.All(items, item =>
        {
            Assert.Equal(when, item.GetProperty("timestamp").GetDateTimeOffset());
            Assert.Equal(160, item.GetProperty("title").GetString()!.Length);
            Assert.Equal(400, item.GetProperty("excerpt").GetString()!.Length);
        });
        await mail.Received(1).ReadMessagesAsync("selected", 2, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void MailToolArgumentsOfferOnlyALimit()
    {
        // Arrange
        using var services = MailToolServices();
        using var scope = services.CreateScope();
        var tool = scope.ServiceProvider.GetRequiredKeyedService<AgentToolRegistration>("tayos.mail");

        // Act
        var arguments = tool.ArgumentSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name).ToArray();

        // Assert
        Assert.Equal(["limit"], arguments);
    }

    private static ServiceProvider MailToolServices()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddMail();
        return builder.Services.BuildServiceProvider();
    }

    [Fact]
    public async Task CalendarToolKeepsShiftedAllDayEventsUntilTheirActualEnd()
    {
        // Arrange
        var agenda = Substitute.For<ICalendarAgenda>();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 1, 0, 0, TimeSpan.Zero));
        var day = new DateOnly(2026, 12, 20);
        var midnight = new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);
        agenda.ReadIncludedCalendarAsync("account", "calendar", Arg.Any<CancellationToken>()).Returns(new CalendarReadSelection(
            new("calendar", "Selected", [
                new("shifted", null, "Still ongoing", midnight.AddHours(-16), midnight.AddHours(8), day, day.AddDays(1),
                    "busy", "none", false),
                new("date-only", null, "Already ended", midnight.AddDays(-1), midnight, day, day.AddDays(1), "busy", "none", false)
            ]), Guid.Empty));
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddCalendar();
        builder.Services.AddSingleton<TimeProvider>(clock);
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();
        var tool = scope.ServiceProvider.GetRequiredKeyedService<AgentToolRegistration>("tayos.calendar");
        var user = TestUsers.Features(Guid.NewGuid());
        user.Features.Set(agenda);

        // Act
        var result = await tool.ReadAsync(scope.ServiceProvider.GetRequiredService<IAgentToolHandlerResolver>(), user, new AgentCalendarResource("account", "calendar"),
            JsonSerializer.SerializeToElement(new { }), default);

        // Assert
        Assert.Equal("shifted", Assert.Single(result.GetProperty("untrustedSourceItems").EnumerateArray()).GetProperty("reference").GetString());
    }

    private static readonly DateTimeOffset Morning = DateTimeOffset.Parse("2027-03-14T09:00:00Z");
    private const string Zone = "America/Los_Angeles";

    [Fact]
    public async Task CalendarToolResolvesFloatingEventsBeforeFilteringAndOrdering()
    {
        // Arrange
        using var calendar = new FloatingCalendar();

        // Act
        var result = await calendar.Tool.ReadAsync(calendar.Handlers, calendar.User, calendar.Resource,
            JsonSerializer.SerializeToElement(new { timeZoneId = Zone }), default);

        // Assert
        var items = result.GetProperty("untrustedSourceItems").EnumerateArray().ToArray();
        Assert.Equal(["instant", "floating"], items.Select(item => item.GetProperty("reference").GetString()));
        Assert.Equal(Morning.AddHours(7), items[1].GetProperty("timestamp").GetDateTimeOffset());
    }

    [Fact]
    public async Task ACalendarBriefingResolvesFloatingEventsInTheGivenTimeZone()
    {
        // Arrange
        using var calendar = new FloatingCalendar();

        // Act
        var briefing = await calendar.Tool.ReadBriefingAsync(calendar.Handlers, calendar.User, calendar.Resource, default,
            TimeZoneInfo.FindSystemTimeZoneById(Zone));

        // Assert
        Assert.Equal(Morning.AddHours(7), briefing[1].Excerpt.Timestamp);
    }

    [Fact]
    public async Task ACalendarBriefingWithoutATimeZoneShowsFloatingEventsAsLocalTime()
    {
        // Arrange
        using var calendar = new FloatingCalendar();

        // Act
        var briefing = await calendar.Tool.ReadBriefingAsync(calendar.Handlers, calendar.User, calendar.Resource, default);

        // Assert
        var floating = Assert.Single(briefing, item => item.Excerpt.Reference == "floating");
        Assert.Null(floating.Excerpt.Timestamp);
        Assert.Equal("Local time (floating): 2027-03-14 09:00", floating.Excerpt.Excerpt);
    }

    private sealed class FloatingCalendar : IDisposable
    {
        private readonly ServiceProvider _services;
        private readonly IServiceScope _scope;

        public FloatingCalendar()
        {
            var agenda = Substitute.For<ICalendarAgenda>();
            agenda.ReadIncludedCalendarAsync("account", "calendar", Arg.Any<CancellationToken>()).Returns(new CalendarReadSelection(
                new("calendar", "Selected", [
                    new("floating", null, "Local morning", Morning, Morning.AddHours(1), null, null, "busy", "", false)
                        { IsFloating = true },
                    new("instant", null, "Fixed time", Morning.AddHours(5), Morning.AddHours(6), null, null, "busy", "", false)
                ]), Guid.Empty));
            var builder = Host.CreateEmptyApplicationBuilder(null);
            builder.TayOs.AddCalendar();
            builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(Morning.AddHours(3)));
            _services = builder.Services.BuildServiceProvider();
            _scope = _services.CreateScope();
            Tool = _scope.ServiceProvider.GetRequiredKeyedService<AgentToolRegistration>("tayos.calendar");
            Handlers = _scope.ServiceProvider.GetRequiredService<IAgentToolHandlerResolver>();
            User = TestUsers.Features(Guid.NewGuid());
            User.Features.Set(agenda);
        }

        public AgentToolRegistration Tool { get; }
        public IAgentToolHandlerResolver Handlers { get; }
        public ITayOsUser User { get; }
        public AgentCalendarResource Resource { get; } = new("account", "calendar");

        public void Dispose()
        {
            _scope.Dispose();
            _services.Dispose();
        }
    }
}
