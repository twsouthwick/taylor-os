using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PostgresAgentOrchestratorTests
{
    private readonly IJobQueue _queue = Substitute.For<IJobQueue>();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new();

    private AgentOrchestrator Orchestrator => new(_queue,
        [JobRegistration.For<DashboardJobPayload>(MailJobKinds.ApplyCleanupPlan, replaySafe: true)]);

    [Fact]
    public async Task AnUnreadableResultDoesNotHideTheJobOrTheRestOfTheOwnersJobs()
    {
        var unreadable = Job("Broken") with { Progress = 50, Message = "Saved partial progress." };
        var healthy = Job("Healthy") with { Status = WorkItemStatus.Completed };
        SetListedJobs(unreadable, healthy);
        var result = new JobResult([new("sample", "Read", "Synthetic summary")], [], 1, 0) { CardJson = "{\"type\":\"AdaptiveCard\"}" };
        _queue.TryReadResult(healthy, out Arg.Any<JobResult?>()).Returns(call =>
        {
            call[1] = result;
            return true;
        });

        var listed = await Orchestrator.GetAllAsync();

        Assert.Collection(listed, broken =>
        {
            Assert.Equal(unreadable.Id.ToString(), broken.Id);
            Assert.Equal(50, broken.PercentComplete);
            Assert.Equal("Saved partial progress. " + AgentOrchestrator.UnreadableResultMessage, broken.Message);
            Assert.Empty(broken.Summaries);
            Assert.Null(broken.ResultCardJson);
        }, completed =>
        {
            Assert.Equal("Healthy", completed.Title);
            Assert.Equal(1, completed.SuccessfulSteps);
            Assert.Equal("Synthetic summary", Assert.Single(completed.Summaries).Value);
            Assert.Equal(result.CardJson, completed.ResultCardJson);
        });
    }

    [Fact]
    public async Task ConfirmationUsesTheOwnersPreviewAndReturnsTheQueueAcknowledgement()
    {
        var request = new TabWorkRequest("confirm", "mail", "Simulate cleanup", Kind: MailJobKinds.ApplyCleanupPlan,
            ConnectionAlias: "workiq", PreviewJobId: Guid.NewGuid());
        var job = Job(request.Title) with { ConnectionAlias = "personal", ReplaySafe = true, Kind = request.Kind };
        var rejected = new InvalidOperationException("Confirm a completed cleanup preview before queueing cleanup.");
        _queue.EnqueueAsync(request with { Id = "repeat" }, true, default).Returns(job);
        _queue.EnqueueAsync(request, true, default).Returns(_ => throw rejected, _ => job);

        Assert.Same(rejected, await Assert.ThrowsAsync<InvalidOperationException>(() => Orchestrator.QueueAsync(request)));
        var queued = await Orchestrator.QueueAsync(request);
        var repeated = await Orchestrator.QueueAsync(request with { Id = "repeat" });

        Assert.Equal((job.Id.ToString(), "personal", WorkItemStatus.Queued), (queued.Id, queued.ConnectionAlias, queued.Status));
        Assert.Equal(queued.Id, repeated.Id);
    }

    [Fact]
    public async Task AModulesPayloadShowsItsSourceAndTitleOrElseItsKind()
    {
        var module = Job("unused") with
        {
            Kind = TestModuleJobHandler.Kind, Payload = JsonSerializer.Serialize(new TestModulePayload("module", "Module digest", "Note"))
        };
        var unlabeled = module with { Id = Guid.NewGuid(), Payload = """{"Count":1}""" };
        SetListedJobs(module, unlabeled);

        var listed = await Orchestrator.GetAllAsync();

        Assert.Equal([("module", "Module digest"), ("TestModule.Digest", "TestModule.Digest")], listed.Select(job => (job.Source, job.Title)));
    }

    private void SetListedJobs(params JobSnapshot[] jobs) =>
        _queue.ListAsync(Arg.Any<Func<JobSnapshot, WorkItemProgress>>(), default)
            .Returns(call => jobs.Select(call.Arg<Func<JobSnapshot, WorkItemProgress>>()).ToList());

    private JobSnapshot Job(string title) => new()
    {
        Id = Guid.NewGuid(), OwnerId = _owner, UpdatedAt = _time.GetUtcNow(), Status = WorkItemStatus.Queued,
        Payload = JsonSerializer.Serialize(new DashboardJobPayload("mail", title, null))
    };
}
