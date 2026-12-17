using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PostgresAgentOrchestratorTests
{
    private readonly IJobQueue _queue = Substitute.For<IJobQueue>();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new();

    private PostgresAgentOrchestrator Orchestrator => new(_queue,
        [JobHandlerRegistration.For<DashboardJobPayload>(JobKind.ApplyCleanupPlan, replaySafe: true)]);

    [Fact]
    public async Task AnUnreadableResultDoesNotHideTheJobOrTheRestOfTheOwnersJobs()
    {
        var unreadable = Job("Broken") with { Progress = 50, Message = "Saved partial progress." };
        var healthy = Job("Healthy") with { Status = WorkItemStatus.Completed };
        _queue.ListAsync(_owner, default).Returns(new[] { unreadable, healthy });
        var result = new JobResult([new("sample", "Read", "Synthetic summary")], [], 1, 0);
        _queue.TryReadResult(healthy, out Arg.Any<JobResult?>()).Returns(call =>
        {
            call[1] = result;
            return true;
        });

        var listed = await Orchestrator.GetAllAsync(_owner);

        Assert.Collection(listed, broken =>
        {
            Assert.Equal(unreadable.Id.ToString(), broken.Id);
            Assert.Equal(50, broken.PercentComplete);
            Assert.Equal("Saved partial progress. " + PostgresAgentOrchestrator.UnreadableResultMessage, broken.Message);
            Assert.Empty(broken.Summaries);
        }, completed =>
        {
            Assert.Equal("Healthy", completed.Title);
            Assert.Equal(1, completed.SuccessfulSteps);
            Assert.Equal("Synthetic summary", Assert.Single(completed.Summaries).Value);
        });
    }

    [Fact]
    public async Task ConfirmationUsesTheOwnersPreviewAndReturnsTheQueueAcknowledgement()
    {
        var other = Guid.NewGuid();
        var request = new TabWorkRequest("confirm", "mail", "Simulate cleanup", Kind: JobKind.ApplyCleanupPlan,
            ConnectionAlias: "workiq", PreviewJobId: Guid.NewGuid());
        var job = Job(request.Title) with { ConnectionAlias = "personal", ReplaySafe = true, Kind = request.Kind };
        var rejected = new InvalidOperationException("Confirm a completed cleanup preview before queueing cleanup.");
        _queue.EnqueueAsync(_owner, request, true, default).Returns(job);
        _queue.EnqueueAsync(_owner, request with { Id = "repeat" }, true, default).Returns(job);
        _queue.EnqueueAsync(other, request, true, default).ThrowsAsync(rejected);

        Assert.Same(rejected, await Assert.ThrowsAsync<InvalidOperationException>(() => Orchestrator.QueueAsync(other, request)));
        var queued = await Orchestrator.QueueAsync(_owner, request);
        var repeated = await Orchestrator.QueueAsync(_owner, request with { Id = "repeat" });

        Assert.Equal((job.Id.ToString(), "personal", WorkItemStatus.Queued), (queued.Id, queued.ConnectionAlias, queued.Status));
        Assert.Equal(queued.Id, repeated.Id);
    }

    private JobSnapshot Job(string title) => new()
    {
        Id = Guid.NewGuid(), OwnerId = _owner, UpdatedAt = _time.GetUtcNow(), Status = WorkItemStatus.Queued,
        Payload = JsonSerializer.Serialize(new DashboardJobPayload("mail", title, null))
    };
}
