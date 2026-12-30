using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using IJobQueue = TayOs.Jobs.IJobQueue;
using TayOs.Tests.Infrastructure;
using TayOs.Testing.Plugin;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PostgresAgentOrchestratorTests : IDisposable
{
    private readonly IJobQueue _queue = Substitute.For<IJobQueue>();
    private readonly IDataProtector _protector = Substitute.For<IDataProtector>();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new();
    private readonly ProtectedJobData _jobData;
    private JobSnapshot[] _listedJobs = [];

    public PostgresAgentOrchestratorTests()
    {
        var protector = new EphemeralDataProtectionProvider().CreateProtector("dashboard-test");
        _protector.CreateProtector(Arg.Any<string>()).Returns(_protector);
        _protector.Protect(Arg.Any<byte[]>()).Returns(call => protector.Protect(call.Arg<byte[]>()));
        _protector.Unprotect(Arg.Any<byte[]>()).Returns(call => protector.Unprotect(call.Arg<byte[]>()));
        _jobData = new(_protector, _time);
        _queue.ListAsync(Arg.Any<Func<JobSnapshot, WorkItemProgress>>(), default)
            .Returns(call => _listedJobs.Select(call.Arg<Func<JobSnapshot, WorkItemProgress>>()).ToList());
    }

    private AgentOrchestrator Orchestrator => ForOwner(_owner);

    private AgentOrchestrator ForOwner(Guid owner) => new(TestUsers.Features(owner), _queue, _jobData,
        [JobRegistration.For<DashboardJobPayload>(MailJobKinds.ApplyCleanupPlan, replaySafe: true)]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshDecodesOnlyJobsWhoseVersionChanged(bool newExecution)
    {
        var unchanged = WithResult(Job("Unchanged") with { Status = WorkItemStatus.Completed }, "Unchanged");
        var updated = WithResult(Job("Updated") with { Status = WorkItemStatus.Completed }, "Original");
        SetListedJobs(unchanged, updated);
        var orchestrator = Orchestrator;

        Assert.Equal(2, (await orchestrator.GetAllAsync()).Count);
        var repeated = await orchestrator.GetAllAsync();
        _protector.Received(2).Unprotect(Arg.Any<byte[]>());
        Assert.Equal(["Unchanged", "Original"], repeated.Select(job => Assert.Single(job.Summaries).Value));

        updated = WithResult(newExecution ? updated with { ExecutionId = Guid.NewGuid() }
            : updated with { UpdatedAt = updated.UpdatedAt.AddSeconds(1) }, "Updated");
        SetListedJobs(updated, unchanged);
        var changed = await Orchestrator.GetAllAsync();

        _protector.Received(3).Unprotect(Arg.Any<byte[]>());
        Assert.Equal(["Updated", "Unchanged"], changed.Select(job => Assert.Single(job.Summaries).Value));
    }

    [Fact]
    public async Task ReconnectedJobShowsItsNewStatusEvenWhenTheTimestampDidNotChange()
    {
        var reconnect = WithResult(Job("Sync") with { Status = WorkItemStatus.Reconnect, Message = "Reconnect the account." }, "Saved");
        SetListedJobs(reconnect);
        var orchestrator = Orchestrator;
        Assert.Equal(WorkItemStatus.Reconnect, Assert.Single(await orchestrator.GetAllAsync()).Status);

        var failed = reconnect with { Status = WorkItemStatus.Failed, Message = "Reconnected. Waiting for the next sync." };
        SetListedJobs(failed);
        _queue.GetAsync(failed.Id, default).Returns(failed);

        var details = Assert.IsType<WorkItemProgress>(await orchestrator.GetByIdAsync(failed.Id.ToString()));
        Assert.Equal((WorkItemStatus.Failed, failed.Message, reconnect.UpdatedAt), (details.Status, details.Message, details.UpdatedAt));
        Assert.Equal(details, Assert.Single(await orchestrator.GetAllAsync()));
        _protector.Received(2).Unprotect(Arg.Any<byte[]>());
    }

    [Fact]
    public async Task CachedProgressCannotBeReadByAnotherOwner()
    {
        var alice = WithResult(Job("Alice"), "Alice's result");
        SetListedJobs(alice);
        await Orchestrator.GetAllAsync();
        var bobId = Guid.NewGuid();
        var bobOrchestrator = ForOwner(bobId);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bobOrchestrator.GetAllAsync());
        SetListedJobs(WithResult(alice with { OwnerId = bobId }, "Bob's result"));
        Assert.Equal("Bob's result", Assert.Single(Assert.Single(await bobOrchestrator.GetAllAsync()).Summaries).Value);

        SetListedJobs(alice);
        Assert.Equal("Alice's result", Assert.Single(Assert.Single(await Orchestrator.GetAllAsync()).Summaries).Value);
        _protector.Received(2).Unprotect(Arg.Any<byte[]>());
    }

    [Fact]
    public async Task CachedProgressExpiresUsingTheInjectedClock()
    {
        SetListedJobs(WithResult(Job("Done") with { Status = WorkItemStatus.Completed }, "Saved"));
        var orchestrator = Orchestrator;
        await orchestrator.GetAllAsync();
        _time.Advance(TimeSpan.FromMinutes(6));

        var progress = Assert.Single(await orchestrator.GetAllAsync());

        Assert.Equal("Saved", Assert.Single(progress.Summaries).Value);
        _protector.Received(2).Unprotect(Arg.Any<byte[]>());
    }

    [Fact]
    public async Task AnUnreadableResultDoesNotHideTheJobOrTheRestOfTheOwnersJobs()
    {
        var unreadable = Job("Broken") with
        {
            Progress = 50, Message = "Saved partial progress.", Result = "\"not protected\""
        };
        var healthy = WithResult(Job("Healthy") with { Status = WorkItemStatus.Completed }, "Synthetic summary");
        SetListedJobs(unreadable, healthy);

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
            Assert.Equal("""{"type":"AdaptiveCard"}""", completed.ResultCardJson);
        });

        SetListedJobs(WithResult(unreadable, "Result recovered"), healthy);
        var recovered = (await Orchestrator.GetAllAsync())[0];
        Assert.Equal(unreadable.Message, recovered.Message);
        Assert.Equal("Result recovered", Assert.Single(recovered.Summaries).Value);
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
            Kind = TestModuleJobHandler.Kind,
            Payload = """{"Source":"discarded","Sour\u0063e":"module","Title":"Module digest","Nested":{"Title":"not the title"}}"""
        };
        var unlabeled = module with { Id = Guid.NewGuid(), Payload = """{"Source":"","Title":"discarded","Title":[1]}""" };
        SetListedJobs(module, unlabeled);

        var listed = await Orchestrator.GetAllAsync();

        Assert.Equal([("module", "Module digest"), ("TestModule.Digest", "TestModule.Digest")], listed.Select(job => (job.Source, job.Title)));
    }

    [Fact]
    public async Task OnlyJobsTheirOwnerCoalescesShareARepeatScope()
    {
        JobKind refresh = new("Test.Refresh"), sync = new("Test.Sync");
        var orchestrator = new AgentOrchestrator(TestUsers.Features(_owner), _queue, _jobData,
        [
            JobRegistration.For<DashboardJobPayload>(MailJobKinds.ApplyCleanupPlan, replaySafe: true),
            JobRegistration.For<DashboardJobPayload>(refresh, replaySafe: true) with { Coalescing = JobCoalescing.SameKind },
            JobRegistration.For<DashboardJobPayload>(sync, replaySafe: true) with { Coalescing = JobCoalescing.SameKindAndConnection },
        ]);
        SetListedJobs(Job("Cleanup") with { Kind = MailJobKinds.ApplyCleanupPlan },
            Job("Refresh") with { Kind = refresh, ConnectionAlias = "work" },
            Job("Sync") with { Kind = sync, ConnectionAlias = "work" });

        var listed = await orchestrator.GetAllAsync();

        Assert.Equal([null, "Test.Refresh", "Test.Sync/work"], listed.Select(job => job.RepeatScope));
    }

    [Fact]
    public async Task JobsGetTheFirstViewTheirOwnerRegistered()
    {
        JobKind owned = new("Test.Owned"), other = new("Test.Other");
        var view = new WorkItemView("View it", "Owner", "owner-pane", "items", "id");
        var first = Substitute.For<IWorkItemViewSource>();
        first.Find(Arg.Is<WorkItemProgress>(job => job.Kind == owned)).Returns(view);
        var second = Substitute.For<IWorkItemViewSource>();
        second.Find(Arg.Any<WorkItemProgress>()).Returns(view with { Label = "Too late" });
        var orchestrator = new AgentOrchestrator(TestUsers.Features(_owner), _queue, _jobData,
            [JobRegistration.For<DashboardJobPayload>(owned), JobRegistration.For<DashboardJobPayload>(other)], views: [first, second]);
        SetListedJobs(Job("Owned") with { Kind = owned }, Job("Other") with { Kind = other });

        Assert.Equal([view, view with { Label = "Too late" }], (await orchestrator.GetAllAsync()).Select(job => job.View));
    }

    private JobSnapshot WithResult(JobSnapshot job, string summary) => job with
    {
        Result = _jobData.SealResult(job.OwnerId, job.ExecutionId, JsonSerializer.Serialize(
            new JobResult([new("sample", "Read", summary)], [], 1, 0) { CardJson = """{"type":"AdaptiveCard"}""" }))
    };

    private void SetListedJobs(params JobSnapshot[] jobs) => _listedJobs = jobs;

    private JobSnapshot Job(string title) => new()
    {
        Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), OwnerId = _owner, UpdatedAt = _time.GetUtcNow(), Status = WorkItemStatus.Queued,
        Payload = JsonSerializer.Serialize(new DashboardJobPayload("mail", title, null))
    };

    public void Dispose() => _jobData.Dispose();
}
