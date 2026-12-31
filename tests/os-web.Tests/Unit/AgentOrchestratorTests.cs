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
public sealed class AgentOrchestratorTests : IDisposable
{
    private readonly IJobQueue _queue = Substitute.For<IJobQueue>();
    private readonly IDataProtector _protector = Substitute.For<IDataProtector>();
    private readonly Guid _owner = Guid.NewGuid();
    private readonly FakeTimeProvider _time = new();
    private readonly ProtectedJobData _jobData;
    private JobSnapshot[] _listedJobs = [];

    public AgentOrchestratorTests()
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

    [Fact]
    public async Task ARepeatedRefreshDoesNotDecodeUnchangedJobsAgain()
    {
        // Arrange
        SetListedJobs(WithResult(Job("Unchanged") with { Status = WorkItemStatus.Completed }, "Unchanged"),
            WithResult(Job("Updated") with { Status = WorkItemStatus.Completed }, "Original"));
        var orchestrator = Orchestrator;
        await orchestrator.GetAllAsync();

        // Act
        var repeated = await orchestrator.GetAllAsync();

        // Assert
        Assert.Equal(["Unchanged", "Original"], repeated.Select(job => Assert.Single(job.Summaries).Value));
        _protector.Received(2).Unprotect(Arg.Any<byte[]>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefreshDecodesOnlyJobsWhoseVersionChanged(bool newExecution)
    {
        // Arrange
        var unchanged = WithResult(Job("Unchanged") with { Status = WorkItemStatus.Completed }, "Unchanged");
        var updated = WithResult(Job("Updated") with { Status = WorkItemStatus.Completed }, "Original");
        SetListedJobs(unchanged, updated);
        await Orchestrator.GetAllAsync();
        updated = WithResult(newExecution ? updated with { ExecutionId = Guid.NewGuid() }
            : updated with { UpdatedAt = updated.UpdatedAt.AddSeconds(1) }, "Updated");
        SetListedJobs(updated, unchanged);

        // Act
        var changed = await Orchestrator.GetAllAsync();

        // Assert
        Assert.Equal(["Updated", "Unchanged"], changed.Select(job => Assert.Single(job.Summaries).Value));
        _protector.Received(3).Unprotect(Arg.Any<byte[]>());
    }

    [Fact]
    public async Task ReconnectedJobShowsItsNewStatusEvenWhenTheTimestampDidNotChange()
    {
        // Arrange
        var reconnect = WithResult(Job("Sync") with { Status = WorkItemStatus.Reconnect, Message = "Reconnect the account." }, "Saved");
        SetListedJobs(reconnect);
        var orchestrator = Orchestrator;
        var cached = await orchestrator.GetAllAsync();
        var failed = reconnect with { Status = WorkItemStatus.Failed, Message = "Reconnected. Waiting for the next sync." };
        SetListedJobs(failed);

        // Act
        var listed = Assert.Single(await orchestrator.GetAllAsync());

        // Assert
        Assert.Equal(WorkItemStatus.Reconnect, Assert.Single(cached).Status);
        Assert.Equal((WorkItemStatus.Failed, failed.Message, reconnect.UpdatedAt), (listed.Status, listed.Message, listed.UpdatedAt));
        _protector.Received(2).Unprotect(Arg.Any<byte[]>());
    }

    [Fact]
    public async Task AReconnectedJobsDetailsShowItsNewStatusEvenWhenTheTimestampDidNotChange()
    {
        // Arrange
        var reconnect = WithResult(Job("Sync") with { Status = WorkItemStatus.Reconnect, Message = "Reconnect the account." }, "Saved");
        SetListedJobs(reconnect);
        var orchestrator = Orchestrator;
        await orchestrator.GetAllAsync();
        var failed = reconnect with { Status = WorkItemStatus.Failed, Message = "Reconnected. Waiting for the next sync." };
        SetListedJobs(failed);
        _queue.GetAsync(failed.Id, default).Returns(failed);
        var listed = (await ForOwner(_owner).GetAllAsync()).Single();

        // Act
        var details = await orchestrator.GetByIdAsync(failed.Id.ToString());

        // Assert
        var progress = Assert.IsType<WorkItemProgress>(details);
        Assert.Equal((WorkItemStatus.Failed, failed.Message, reconnect.UpdatedAt), (progress.Status, progress.Message, progress.UpdatedAt));
        Assert.Equal(listed, progress);
    }

    [Fact]
    public async Task CachedProgressCannotBeReadByAnotherOwner()
    {
        // Arrange
        SetListedJobs(WithResult(Job("Alice"), "Alice's result"));
        await Orchestrator.GetAllAsync();
        var bobOrchestrator = ForOwner(Guid.NewGuid());

        // Act & Assert
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bobOrchestrator.GetAllAsync());
    }

    [Fact]
    public async Task AnotherOwnersJobWithTheSameIdIsDecodedForThatOwner()
    {
        // Arrange
        var alice = WithResult(Job("Alice"), "Alice's result");
        SetListedJobs(alice);
        await Orchestrator.GetAllAsync();
        var bobId = Guid.NewGuid();
        var bobOrchestrator = ForOwner(bobId);
        SetListedJobs(WithResult(alice with { OwnerId = bobId }, "Bob's result"));

        // Act
        var listed = await bobOrchestrator.GetAllAsync();

        // Assert
        Assert.Equal("Bob's result", Assert.Single(Assert.Single(listed).Summaries).Value);
        _protector.Received(2).Unprotect(Arg.Any<byte[]>());
    }

    [Fact]
    public async Task AnOwnersCachedProgressSurvivesAnotherOwnersReadOfTheSameJobId()
    {
        // Arrange
        var alice = WithResult(Job("Alice"), "Alice's result");
        SetListedJobs(alice);
        await Orchestrator.GetAllAsync();
        var bobId = Guid.NewGuid();
        SetListedJobs(WithResult(alice with { OwnerId = bobId }, "Bob's result"));
        await ForOwner(bobId).GetAllAsync();
        SetListedJobs(alice);

        // Act
        var listed = await Orchestrator.GetAllAsync();

        // Assert
        Assert.Equal("Alice's result", Assert.Single(Assert.Single(listed).Summaries).Value);
        _protector.Received(2).Unprotect(Arg.Any<byte[]>());
    }

    [Fact]
    public async Task CachedProgressExpiresUsingTheInjectedClock()
    {
        // Arrange
        SetListedJobs(WithResult(Job("Done") with { Status = WorkItemStatus.Completed }, "Saved"));
        var orchestrator = Orchestrator;
        await orchestrator.GetAllAsync();
        _time.Advance(TimeSpan.FromMinutes(6));

        // Act
        var progress = Assert.Single(await orchestrator.GetAllAsync());

        // Assert
        Assert.Equal("Saved", Assert.Single(progress.Summaries).Value);
        _protector.Received(2).Unprotect(Arg.Any<byte[]>());
    }

    [Fact]
    public async Task AnUnreadableResultDoesNotHideTheJobOrTheRestOfTheOwnersJobs()
    {
        // Arrange
        var unreadable = Job("Broken") with
        {
            Progress = 50, Message = "Saved partial progress.", Result = "\"not protected\""
        };
        var healthy = WithResult(Job("Healthy") with { Status = WorkItemStatus.Completed }, "Synthetic summary");
        SetListedJobs(unreadable, healthy);

        // Act
        var listed = await Orchestrator.GetAllAsync();

        // Assert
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
    }

    [Fact]
    public async Task AJobWhoseResultBecomesReadableShowsTheRecoveredResult()
    {
        // Arrange
        var unreadable = Job("Broken") with
        {
            Progress = 50, Message = "Saved partial progress.", Result = "\"not protected\""
        };
        var healthy = WithResult(Job("Healthy") with { Status = WorkItemStatus.Completed }, "Synthetic summary");
        SetListedJobs(unreadable, healthy);
        await Orchestrator.GetAllAsync();
        SetListedJobs(WithResult(unreadable, "Result recovered"), healthy);

        // Act
        var recovered = (await Orchestrator.GetAllAsync())[0];

        // Assert
        Assert.Equal(unreadable.Message, recovered.Message);
        Assert.Equal("Result recovered", Assert.Single(recovered.Summaries).Value);
    }

    private static readonly TabWorkRequest Confirmation = new("confirm", "mail", "Simulate cleanup", Kind: MailJobKinds.ApplyCleanupPlan,
        ConnectionAlias: "workiq", PreviewJobId: Guid.NewGuid());

    private JobSnapshot ConfirmedJob() =>
        Job(Confirmation.Title) with { ConnectionAlias = "personal", ReplaySafe = true, Kind = Confirmation.Kind };

    [Fact]
    public async Task ARejectedConfirmationRethrowsTheQueuesError()
    {
        // Arrange
        var rejected = new InvalidOperationException("Confirm a completed cleanup preview before queueing cleanup.");
        _queue.EnqueueAsync(Confirmation, true, default).Returns(Task.FromException<JobSnapshot>(rejected));

        // Act
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => Orchestrator.QueueAsync(Confirmation));

        // Assert
        Assert.Same(rejected, thrown);
    }

    [Fact]
    public async Task ConfirmationUsesTheOwnersPreviewAndReturnsTheQueueAcknowledgement()
    {
        // Arrange
        var job = ConfirmedJob();
        _queue.EnqueueAsync(Confirmation, true, default).Returns(job);

        // Act
        var queued = await Orchestrator.QueueAsync(Confirmation);

        // Assert
        Assert.Equal((job.Id.ToString(), "personal", WorkItemStatus.Queued), (queued.Id, queued.ConnectionAlias, queued.Status));
    }

    [Fact]
    public async Task ARepeatedConfirmationReturnsTheAlreadyQueuedJob()
    {
        // Arrange
        var job = ConfirmedJob();
        _queue.EnqueueAsync(Confirmation, true, default).Returns(job);
        _queue.EnqueueAsync(Confirmation with { Id = "repeat" }, true, default).Returns(job);
        var queued = await Orchestrator.QueueAsync(Confirmation);

        // Act
        var repeated = await Orchestrator.QueueAsync(Confirmation with { Id = "repeat" });

        // Assert
        Assert.Equal(queued.Id, repeated.Id);
    }

    [Fact]
    public async Task AModulesPayloadShowsItsSourceAndTitleOrElseItsKind()
    {
        // Arrange
        var module = Job("unused") with
        {
            Kind = TestModuleJobHandler.Kind,
            Payload = """{"Source":"discarded","Sour\u0063e":"module","Title":"Module digest","Nested":{"Title":"not the title"}}"""
        };
        var unlabeled = module with { Id = Guid.NewGuid(), Payload = """{"Source":"","Title":"discarded","Title":[1]}""" };
        SetListedJobs(module, unlabeled);

        // Act
        var listed = await Orchestrator.GetAllAsync();

        // Assert
        Assert.Equal([("module", "Module digest"), ("TestModule.Digest", "TestModule.Digest")], listed.Select(job => (job.Source, job.Title)));
    }

    [Fact]
    public async Task OnlyJobsTheirOwnerCoalescesShareARepeatScope()
    {
        // Arrange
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

        // Act
        var listed = await orchestrator.GetAllAsync();

        // Assert
        Assert.Equal([null, "Test.Refresh", "Test.Sync/work"], listed.Select(job => job.RepeatScope));
    }

    [Fact]
    public async Task JobsGetTheFirstViewTheirOwnerRegistered()
    {
        // Arrange
        JobKind owned = new("Test.Owned"), other = new("Test.Other");
        var view = new WorkItemView("View it", "Owner", "owner-pane", "items", "id");
        var first = Substitute.For<IWorkItemViewSource>();
        first.Find(Arg.Is<WorkItemProgress>(job => job.Kind == owned)).Returns(view);
        var second = Substitute.For<IWorkItemViewSource>();
        second.Find(Arg.Any<WorkItemProgress>()).Returns(view with { Label = "Too late" });
        var orchestrator = new AgentOrchestrator(TestUsers.Features(_owner), _queue, _jobData,
            [JobRegistration.For<DashboardJobPayload>(owned), JobRegistration.For<DashboardJobPayload>(other)], views: [first, second]);
        SetListedJobs(Job("Owned") with { Kind = owned }, Job("Other") with { Kind = other });

        // Act
        var listed = await orchestrator.GetAllAsync();

        // Assert
        Assert.Equal([view, view with { Label = "Too late" }], listed.Select(job => job.View));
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
