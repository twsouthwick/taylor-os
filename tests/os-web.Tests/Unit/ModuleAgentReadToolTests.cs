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
        var registration = Assert.IsAssignableFrom<AgentToolRegistration>(
            Assert.Single(builder.Services, service => service.ServiceType == typeof(AgentToolRegistration)
                && Equals(service.ServiceKey, id)).KeyedImplementationInstance);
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
        Assert.Null(scope.ServiceProvider.GetService<ITayOsUser>());
        await user.AddLinkedFeaturesAsync(scope.ServiceProvider);
        user.Features.Set(agenda);
        user.SetAccountAgentToolScope<ICalendarReadFeature>("Account agenda", "Agenda account", "Connect an agenda account.");

        var mail = Assert.IsAssignableFrom<AgentToolScopeProvider<AgentAccountResource>>(
            user.GetAgentToolScope(typeof(AgentAccountResource)));
        var calendar = Assert.IsAssignableFrom<AgentToolScopeProvider<AgentCalendarResource>>(
            user.GetAgentToolScope(typeof(AgentCalendarResource)));
        var accountFeature = Assert.IsAssignableFrom<AgentToolScopeProvider<AgentAccountResource<ICalendarReadFeature>>>(
            user.GetAgentToolScope(typeof(AgentAccountResource<ICalendarReadFeature>)));
        var calendarSource = new AgentCalendarResource("calendar", "primary");

        // Act
        var resolutions = await Task.WhenAll(
            mail.ResolveResourceAsync(user.Id, "inbox", default),
            calendar.ResolveResourceAsync(user.Id, JsonSerializer.Serialize(calendarSource), default),
            accountFeature.ResolveResourceAsync(user.Id, "calendar", default));

        // Assert
        Assert.Equal(new AgentToolResourceGrant<AgentToolResource>(new AgentAccountResource("inbox"), mailRevision), resolutions[0]);
        Assert.Equal(new AgentToolResourceGrant<AgentToolResource>(calendarSource, calendarRevision)
            { SelectionRevision = selectionRevision }, resolutions[1]);
        Assert.Equal(new AgentToolResourceGrant<AgentToolResource>(
            new AgentAccountResource<ICalendarReadFeature>("calendar", calendarRevision), calendarRevision), resolutions[2]);
    }

    [Fact]
    public async Task MailToolBoundsTheProviderReadAndTrimsEveryExcerpt()
    {
        var mail = Substitute.For<IMailContentSource>();
        var when = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        mail.ReadMessagesAsync("selected", 2, Arg.Any<CancellationToken>()).Returns(
            Enumerable.Range(1, 8).Select(i => new MailContent($"message-{i}", "sender", new('s', 200), new('x', 900))
                { ReceivedAt = when }).ToArray());
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddMail();
        var owner = Guid.NewGuid();
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();
        var user = TestUsers.Features(owner);
        var reads = Substitute.For<IUserMail>();
        reads.Content.Returns(mail);
        user.Features.Set(reads);
        var tool = scope.ServiceProvider.GetRequiredKeyedService<AgentToolRegistration>("tayos.mail");
        Assert.Equal(["limit"], tool.ArgumentSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name));
        var result = await tool.ReadAsync(scope.ServiceProvider.GetRequiredService<IAgentToolHandlerResolver>(), user, new AgentAccountResource("selected"),
            JsonSerializer.SerializeToElement(new { limit = 2 }), default);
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
    public async Task CalendarToolKeepsShiftedAllDayEventsUntilTheirActualEnd()
    {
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
        var result = await tool.ReadAsync(scope.ServiceProvider.GetRequiredService<IAgentToolHandlerResolver>(), user, new AgentCalendarResource("account", "calendar"),
            JsonSerializer.SerializeToElement(new { }), default);
        Assert.Equal("shifted", Assert.Single(result.GetProperty("untrustedSourceItems").EnumerateArray()).GetProperty("reference").GetString());
    }

    [Fact]
    public async Task CalendarToolResolvesFloatingEventsBeforeFilteringAndOrdering()
    {
        var morning = DateTimeOffset.Parse("2027-03-14T09:00:00Z");
        var agenda = Substitute.For<ICalendarAgenda>();
        agenda.ReadIncludedCalendarAsync("account", "calendar", Arg.Any<CancellationToken>()).Returns(new CalendarReadSelection(
            new("calendar", "Selected", [
                new("floating", null, "Local morning", morning, morning.AddHours(1), null, null, "busy", "", false)
                    { IsFloating = true },
                new("instant", null, "Fixed time", morning.AddHours(5), morning.AddHours(6), null, null, "busy", "", false)
            ]), Guid.Empty));
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddCalendar();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(morning.AddHours(3)));
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();
        var tool = scope.ServiceProvider.GetRequiredKeyedService<AgentToolRegistration>("tayos.calendar");
        var handlers = scope.ServiceProvider.GetRequiredService<IAgentToolHandlerResolver>();
        var user = TestUsers.Features(Guid.NewGuid());
        user.Features.Set(agenda);
        var resource = new AgentCalendarResource("account", "calendar");
        const string zone = "America/Los_Angeles";

        var result = await tool.ReadAsync(handlers, user, resource,
            JsonSerializer.SerializeToElement(new { timeZoneId = zone }), default);
        var items = result.GetProperty("untrustedSourceItems").EnumerateArray().ToArray();
        Assert.Equal(["instant", "floating"], items.Select(item => item.GetProperty("reference").GetString()));
        Assert.Equal(morning.AddHours(7), items[1].GetProperty("timestamp").GetDateTimeOffset());

        var briefing = await tool.ReadBriefingAsync(handlers, user, resource, default,
            TimeZoneInfo.FindSystemTimeZoneById(zone));
        Assert.Equal(morning.AddHours(7), briefing[1].Excerpt.Timestamp);

        var withoutZone = await tool.ReadBriefingAsync(handlers, user, resource, default);
        var floating = Assert.Single(withoutZone, item => item.Excerpt.Reference == "floating");
        Assert.Null(floating.Excerpt.Timestamp);
        Assert.Equal("Local time (floating): 2027-03-14 09:00", floating.Excerpt.Excerpt);
    }
}
