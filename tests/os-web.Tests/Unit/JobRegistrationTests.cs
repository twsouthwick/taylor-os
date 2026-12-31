using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class JobRegistrationTests
{
    private static readonly DashboardJobPayload Payload = new("mail", "Review", "Synthetic description");
    private readonly JobContext _execution = TestUsers.Execution(new JobSnapshot { OwnerId = Guid.NewGuid() }, Substitute.For<IJobLeaseStore>());
    private readonly IJobHandler<DashboardJobPayload> _handler = Substitute.For<IJobHandler<DashboardJobPayload>>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSelectedHandlerReturnsAnOutcomeForTheDeserializedPayload(bool explicitHandler)
    {
        // Arrange
        var genericHandler = explicitHandler ? new UnexpectedHandler() : _handler;
        var resolver = Substitute.For<IJobHandlerResolver>();
        resolver.Resolve<DashboardJobPayload, IJobHandler<DashboardJobPayload>>().Returns(genericHandler);
        resolver.Resolve<DashboardJobPayload, ExplicitHandler>().Returns(new ExplicitHandler(_handler));
        var registration = explicitHandler
            ? JobRegistration.For<DashboardJobPayload, ExplicitHandler>(CalendarJobKinds.SyncCalendar)
            : JobRegistration.For<DashboardJobPayload>(MailJobKinds.BuildCleanupPreview);
        using var cancellation = new CancellationTokenSource();
        var expected = new JobOutcome(new JobResult([], [], 1, 0), "Done.");
        _handler.RunAsync(Payload, _execution, cancellation.Token).Returns(expected);

        // Act
        var outcome = await registration.RunAsync(resolver, JsonSerializer.Serialize(Payload), _execution, cancellation.Token);

        // Assert
        Assert.Same(expected, outcome);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task InvalidPayloadDoesNotReachTheHandler(string json)
    {
        // Arrange
        var resolver = Substitute.For<IJobHandlerResolver>();
        resolver.Resolve<DashboardJobPayload, IJobHandler<DashboardJobPayload>>()
            .Returns(_ => throw new InvalidOperationException("Invalid payloads must not resolve a handler."));
        var registration = JobRegistration.For<DashboardJobPayload>(MailJobKinds.BuildCleanupPreview);

        // Act & Assert
        await Assert.ThrowsAsync<JsonException>(() => registration.RunAsync(resolver, json, _execution, default));
    }

    [Fact]
    public void AModuleBuildsItsOwnPayloadFromTheRequest()
    {
        // Arrange
        using var provider = new ServiceCollection().AddTestModuleJob().BuildServiceProvider();
        var registration = Assert.Single(provider.GetServices<JobRegistration>());
        var request = new TabWorkRequest("request", "module", "Module digest", "synthetic", Kind: TestModuleJobHandler.Kind);

        // Act
        var payload = registration.CreatePayload(request)!;

        // Assert
        Assert.Equal(new TestModulePayload("module", "Module digest", "Note: synthetic"), JsonSerializer.Deserialize<TestModulePayload>(payload));
    }

    [Fact]
    public async Task AModuleBuildsItsOwnPayloadFromTheRequestAndItsHandlerRunsWithIt()
    {
        // Arrange
        using var provider = new ServiceCollection().AddTestModuleJob().AddSingleton(_execution.User).BuildServiceProvider();
        using var scope = provider.CreateScope();
        var registration = Assert.Single(provider.GetServices<JobRegistration>());
        var request = new TabWorkRequest("request", "module", "Module digest", "synthetic", Kind: TestModuleJobHandler.Kind);
        var payload = registration.CreatePayload(request)!;

        // Act
        var outcome = await registration.RunAsync(scope.ServiceProvider.GetRequiredService<IJobHandlerResolver>(), payload, _execution, default);

        // Assert
        Assert.Equal("Note: synthetic", outcome.Message);
    }

    [Fact]
    public void AModuleJobRunsOnItsOwnLaneWithoutAConnection()
    {
        // Arrange
        using var provider = new ServiceCollection().AddTestModuleJob().BuildServiceProvider();

        // Act
        var registration = Assert.Single(provider.GetServices<JobRegistration>());

        // Assert
        Assert.Equal((":test-module", JobConnection.None), (registration.Lane, registration.Connection));
    }

    [Fact]
    public void AJobWithoutAPayloadBuilderCreatesNoPayloadFromARequest()
    {
        // Arrange
        var registration = JobRegistration.For<DashboardJobPayload>(MailJobKinds.SyncInbox);
        var request = new TabWorkRequest("request", "module", "Module digest", "synthetic", Kind: TestModuleJobHandler.Kind);

        // Act
        var payload = registration.CreatePayload(request);

        // Assert
        Assert.Null(payload);
    }

    [Fact]
    public void AJobWithItsOwnPayloadTypeRejectsAPayloadBuilderOfAnotherType()
    {
        // Arrange
        using var provider = new ServiceCollection().AddTestModuleJob().BuildServiceProvider();
        var registration = Assert.Single(provider.GetServices<JobRegistration>());

        // Act & Assert
        Assert.Throws<ArgumentException>(() => registration.WithPayload(_ => Payload));
    }

    [Theory]
    [InlineData("Recommendations")]
    [InlineData("summaries")]
    public void AResultSectionCantReuseAResultPropertyName(string name)
    {
        // Arrange
        var result = new JobResult([], [], 0, 0);

        // Act & Assert
        Assert.Throws<ArgumentException>(() => result.WithSection(name, Payload));
    }

    [Fact]
    public void AResultSectionReturnsItsTypedPayload()
    {
        // Arrange
        var result = new JobResult([], [], 0, 0);

        // Act
        var section = result.WithSection("Module", Payload).GetSection<DashboardJobPayload>("Module");

        // Assert
        Assert.Equal(Payload, section);
    }

    [Fact]
    public async Task TheRegisteredReaderSuppliesTheTypedInput()
    {
        // Arrange
        var handler = Substitute.For<IJobHandler<JobPayload<string>>>();
        using var provider = new ServiceCollection().AddSingleton(handler).AddSingleton(_execution.User)
            .AddJob<JobPayload<string>, IJobHandler<JobPayload<string>>>(new("test.module"),
                readPayload: JobPayload<string>.Read)
            .BuildServiceProvider();
        var registration = Assert.Single(provider.GetServices<JobRegistration>());
        var expected = new JobOutcome(new JobResult([], [], 1, 0), "Done.");
        handler.RunAsync(new("module", "Review", null, "selected"), _execution, default).Returns(expected);

        // Act
        var outcome = await registration.RunAsync(provider.GetRequiredService<IJobHandlerResolver>(),
            """{"Source":"module","Title":"Review","Input":"selected"}""", _execution, default);

        // Assert
        Assert.Same(expected, outcome);
    }

    [Fact]
    public async Task AnUnregisteredHandlerStillFailsAsARequiredService()
    {
        // Arrange
        var registry = new ServiceCollection().AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(TestModuleJobHandler.Kind);
        using var provider = registry.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IJobHandlerResolver>();
        var registration = Assert.Single(provider.GetServices<JobRegistration>());
        var payload = JsonSerializer.Serialize(Payload);

        // Act
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => registration.RunAsync(resolver, payload, _execution, default));

        // Assert
        Assert.Equal($"No service for type '{typeof(IJobHandler<DashboardJobPayload>)}' has been registered.", failure.Message);
    }

    [Theory]
    [InlineData("""{"Source":"module","Title":"Review"}""")]
    [InlineData("""{"Source":"module","Title":"Review","Input":null}""")]
    public void AJobPayloadRequiresInput(string json)
    {
        // Arrange

        // Act & Assert
        Assert.Throws<JsonException>(() => JobPayload<Guid>.Read(json));
    }

    private sealed class ExplicitHandler(IJobHandler<DashboardJobPayload> handler) : IJobHandler<DashboardJobPayload>
    {
        public Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext execution, CancellationToken cancellationToken) =>
            handler.RunAsync(payload, execution, cancellationToken);
    }

    private sealed class UnexpectedHandler : IJobHandler<DashboardJobPayload>
    {
        public Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext execution, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("This handler must not execute.");
    }
}
