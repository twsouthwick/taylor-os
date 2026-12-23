using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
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
    public async Task DeserializesThePayloadAndRoutesToTheRegisteredHandler(bool explicitHandler)
    {
        var genericHandler = explicitHandler ? Substitute.For<IJobHandler<DashboardJobPayload>>() : _handler;
        using var provider = new ServiceCollection()
            .AddSingleton(genericHandler)
            .AddSingleton(new ExplicitHandler(_handler))
            .AddSingleton(_execution.User)
            .BuildServiceProvider();
        var registration = explicitHandler
            ? JobRegistration.For<DashboardJobPayload, ExplicitHandler>(CalendarJobKinds.SyncCalendar)
            : JobRegistration.For<DashboardJobPayload>(MailJobKinds.BuildCleanupPreview);
        using var cancellation = new CancellationTokenSource();
        var expected = new JobOutcome(new JobResult([], [], 1, 0), "Done.");
        _handler.RunAsync(Payload, _execution, cancellation.Token).Returns(expected);

        Assert.Same(expected, await registration.RunAsync(provider, JsonSerializer.Serialize(Payload), _execution, cancellation.Token));
        if (explicitHandler)
        {
            await genericHandler.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task InvalidPayloadDoesNotReachTheHandler(string json)
    {
        using var provider = new ServiceCollection().AddSingleton(_handler).AddSingleton(_execution.User).BuildServiceProvider();
        var registration = JobRegistration.For<DashboardJobPayload>(MailJobKinds.BuildCleanupPreview);

        await Assert.ThrowsAsync<JsonException>(() => registration.RunAsync(provider, json, _execution, default));

        await _handler.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
    }

    [Fact]
    public async Task AModuleBuildsItsOwnPayloadFromTheRequestAndItsHandlerRunsWithIt()
    {
        using var provider = new ServiceCollection().AddTestModuleJob().AddSingleton(_execution.User).BuildServiceProvider();
        var registration = Assert.Single(provider.GetServices<JobRegistration>());
        var request = new TabWorkRequest("request", "module", "Module digest", "synthetic", Kind: TestModuleJobHandler.Kind);

        var payload = registration.CreatePayload(request)!;
        using var scope = provider.CreateScope();
        var outcome = await registration.RunAsync(scope.ServiceProvider, payload, _execution, default);

        Assert.Equal(new TestModulePayload("module", "Module digest", "Note: synthetic"), JsonSerializer.Deserialize<TestModulePayload>(payload));
        Assert.Equal("Note: synthetic", outcome.Message);
        Assert.Equal((":test-module", JobConnection.None), (registration.Lane, registration.Connection));
        Assert.Null(JobRegistration.For<DashboardJobPayload>(MailJobKinds.SyncInbox).CreatePayload(request));
        Assert.Throws<ArgumentException>(() => registration.WithPayload(_ => Payload));
    }

    [Fact]
    public async Task AHandlerRunsOnlyInItsOwnersScope()
    {
        using var provider = new ServiceCollection().AddSingleton(_handler)
            .AddSingleton(TestUsers.Features(Guid.NewGuid())).BuildServiceProvider();
        var registration = JobRegistration.For<DashboardJobPayload>(MailJobKinds.BuildCleanupPreview);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            registration.RunAsync(provider, JsonSerializer.Serialize(Payload), _execution, default));

        await _handler.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
    }

    [Fact]
    public void AResultSectionCantReuseAResultPropertyName()
    {
        var result = new JobResult([], [], 0, 0);

        Assert.Throws<ArgumentException>(() => result.WithSection("Recommendations", Payload));
        Assert.Throws<ArgumentException>(() => result.WithSection("summaries", Payload));
        Assert.Equal(Payload, result.WithSection("Module", Payload).GetSection<DashboardJobPayload>("Module"));
    }

    [Theory]
    [InlineData("""{"Source":"module","Title":"Review","OldValue":"selected"}""")]
    [InlineData("""{"Source":"module","Title":"Review","Input":"selected","OldValue":"stale"}""")]
    public async Task TheRegisteredReaderSuppliesTheTypedInputFromOldAndNewPayloads(string json)
    {
        var handler = Substitute.For<IJobHandler<JobPayload<string>>>();
        using var provider = new ServiceCollection().AddSingleton(handler).AddSingleton(_execution.User)
            .AddJob<JobPayload<string>, IJobHandler<JobPayload<string>>>(new("test.module"),
                readPayload: json => JobPayload<string>.Read(json, "OldValue"))
            .BuildServiceProvider();
        var registration = Assert.Single(provider.GetServices<JobRegistration>());
        var expected = new JobOutcome(new JobResult([], [], 1, 0), "Done.");
        handler.RunAsync(new("module", "Review", null, "selected"), _execution, default).Returns(expected);

        Assert.Same(expected, await registration.RunAsync(provider, json, _execution, default));
    }

    private sealed class ExplicitHandler(IJobHandler<DashboardJobPayload> handler) : IJobHandler<DashboardJobPayload>
    {
        public Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobContext execution, CancellationToken cancellationToken) =>
            handler.RunAsync(payload, execution, cancellationToken);
    }
}
