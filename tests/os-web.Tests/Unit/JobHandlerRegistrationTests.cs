using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class JobHandlerRegistrationTests
{
    private static readonly DashboardJobPayload Payload = new("mail", "Review", "Synthetic description");
    private readonly JobExecution _execution = new(new JobSnapshot { OwnerId = Guid.NewGuid() }, Substitute.For<IJobQueue>());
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
            .BuildServiceProvider();
        var registration = explicitHandler
            ? JobHandlerRegistration.For<DashboardJobPayload, ExplicitHandler>(JobKind.SyncCalendar)
            : JobHandlerRegistration.For<DashboardJobPayload>(JobKind.BuildCleanupPreview);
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
        using var provider = new ServiceCollection().AddSingleton(_handler).BuildServiceProvider();
        var registration = JobHandlerRegistration.For<DashboardJobPayload>(JobKind.BuildCleanupPreview);

        await Assert.ThrowsAsync<JsonException>(() => registration.RunAsync(provider, json, _execution, default));

        await _handler.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
    }

    private sealed class ExplicitHandler(IJobHandler<DashboardJobPayload> handler) : IJobHandler<DashboardJobPayload>
    {
        public Task<JobOutcome> RunAsync(DashboardJobPayload payload, JobExecution execution, CancellationToken cancellationToken) =>
            handler.RunAsync(payload, execution, cancellationToken);
    }
}
