using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Mail;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Mail;

[Trait("Category", "Unit")]
public sealed class InboxBriefingStateTests
{
    private const string Work = "outlook-1";
    private const string Personal = "gmail-1";
    private static readonly Guid Owner = Guid.NewGuid();
    private readonly FakeBriefing _sample = new();
    private readonly IInboxBriefingInputs _inputs = Substitute.For<IInboxBriefingInputs>();
    private readonly IAgentOrchestratorService _jobs = Substitute.For<IAgentOrchestratorService>();
    private readonly IPaneFailures _failures = Substitute.For<IPaneFailures>();

    public InboxBriefingStateTests()
    {
        _inputs.MailboxesAsync(Arg.Any<CancellationToken>())
            .Returns(call => _sample.MailboxesAsync(call.Arg<CancellationToken>()));
        _inputs.ReadAsync(Work, Arg.Any<CancellationToken>()).Returns(_sample.Briefing);
        _failures.IsTransient(Arg.Any<TimeoutException>()).Returns(true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingOwnerOrInputMailboxDiscardsLateBriefing(bool changeOwner)
    {
        // Arrange
        var pending = new TaskCompletionSource<InboxBriefing?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        var nextOwner = changeOwner ? Guid.NewGuid() : Owner;
        var nextAlias = changeOwner ? Work : Personal;
        var current = _sample.Briefing with { JobId = Guid.NewGuid(), Revision = Guid.NewGuid() };
        using var state = CreateState();
        _inputs.ReadAsync(Work, Arg.Any<CancellationToken>()).Returns(call =>
        {
            oldToken = call.Arg<CancellationToken>();
            return pending.Task;
        });
        var firstLoad = state.SetInputsAsync(Owner, Work, []);
        var busyInOriginalScope = state.Busy;
        _inputs.ReadAsync(nextAlias, Arg.Any<CancellationToken>()).Returns(current);
        await state.SetInputsAsync(nextOwner, nextAlias, []);

        // Act
        pending.SetResult(_sample.Briefing);
        await firstLoad;

        // Assert
        Assert.True(busyInOriginalScope);
        Assert.True(oldToken.IsCancellationRequested);
        Assert.Equal(nextAlias, state.Alias);
        Assert.Same(current, state.Briefing);
        Assert.False(state.Busy);
        await _inputs.DidNotReceive().TriageStatusAsync(Work, oldToken);
    }

    [Theory]
    [InlineData("load")]
    [InlineData("refresh")]
    [InlineData("review")]
    public async Task PendingOperationKeepsBriefingBusy(string operation)
    {
        // Arrange
        _jobs.QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(new TaskCompletionSource<WorkItemProgress>().Task);
        using var state = CreateState();
        if (operation != "load")
        {
            await state.SetInputsAsync(Owner, Work, []);
        }
        _inputs.ReadAsync(Work, Arg.Any<CancellationToken>()).Returns(new TaskCompletionSource<InboxBriefing?>().Task);

        // Act
        _ = operation switch
        {
            "load" => state.SetInputsAsync(Owner, Work, []),
            "refresh" => state.RefreshAsync(() => Task.CompletedTask),
            _ => state.ReviewAsync(BriefingCleanupScope.All, false, () => Task.CompletedTask),
        };

        // Assert
        Assert.True(state.Busy);
    }

    [Fact]
    public async Task DisposalCancelsRefreshWithoutPublishingItsLateResult()
    {
        // Arrange
        var pending = new TaskCompletionSource<WorkItemProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken refreshToken = default;
        _jobs.QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            refreshToken = call.Arg<CancellationToken>();
            return pending.Task;
        });
        using var state = CreateState();
        await state.SetInputsAsync(Owner, Work, []);
        var callbacks = 0;
        Task NotifyAsync()
        {
            callbacks++;
            return Task.CompletedTask;
        }
        var refresh = state.RefreshAsync(NotifyAsync);
        var busyDuringRefresh = state.Busy;
        await state.RefreshAsync(NotifyAsync);

        // Act
        state.Dispose();
        pending.SetResult(Job("refresh", WorkItemStatus.Queued, MailJobKinds.DigestInboxBriefing));
        await refresh;

        // Assert
        Assert.True(busyDuringRefresh);
        Assert.True(refreshToken.IsCancellationRequested);
        Assert.Null(state.RefreshStatus);
        Assert.Equal(0, callbacks);
        await _jobs.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(r => r.ConnectionAlias == Work), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailedLoadKeepsLastBriefing()
    {
        // Arrange
        using var state = CreateState();
        await state.SetInputsAsync(Owner, Work, []);
        _inputs.ReadAsync(Work, Arg.Any<CancellationToken>()).Returns(Task.FromException<InboxBriefing?>(new TimeoutException()));

        // Act
        await state.SetInputsAsync(Owner, Work, []);

        // Assert
        Assert.Same(_sample.Briefing, state.Briefing);
        Assert.Contains("could not be confirmed", state.Notice);
        Assert.False(state.Busy);
    }

    [Fact]
    public async Task FailedLoadKeepsLastBriefingAndNextRefreshRecovers()
    {
        // Arrange
        using var state = CreateState();
        await state.SetInputsAsync(Owner, Work, []);
        _inputs.ReadAsync(Work, Arg.Any<CancellationToken>()).Returns(Task.FromException<InboxBriefing?>(new TimeoutException()));
        await state.SetInputsAsync(Owner, Work, []);
        var recovered = _sample.Briefing with { Revision = Guid.NewGuid() };
        _inputs.ReadAsync(Work, Arg.Any<CancellationToken>()).Returns(recovered);

        // Act
        await state.SetInputsAsync(Owner, Work, []);

        // Assert
        Assert.Same(recovered, state.Briefing);
        Assert.Null(state.Notice);
    }

    [Fact]
    public async Task JobCompletionDuringPreviewLookupIsNotDropped()
    {
        // Arrange
        var planId = _sample.Plan.Id.ToString();
        var pending = new TaskCompletionSource<WorkItemProgress?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.QueueAsync(Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(Job(planId, WorkItemStatus.Queued, MailJobKinds.PrepareBriefingCleanup));
        _jobs.GetByIdAsync(planId, Arg.Any<CancellationToken>()).Returns(pending.Task);
        _inputs.ReadPlanAsync(Work, _sample.Plan.Id, Arg.Any<CancellationToken>()).Returns(_sample.Plan);
        using var state = CreateState();
        await state.SetInputsAsync(Owner, Work, []);
        var review = state.ReviewAsync(BriefingCleanupScope.All, false, () => Task.CompletedTask);

        // Act
        var busyDuringPreview = state.Busy;
        await state.SetInputsAsync(Owner, Work, [Job(planId, WorkItemStatus.Completed, MailJobKinds.PrepareBriefingCleanup)]);
        pending.SetResult(Job(planId, WorkItemStatus.Queued, MailJobKinds.PrepareBriefingCleanup));
        await review;

        // Assert
        Assert.True(busyDuringPreview);
        Assert.Same(_sample.Plan, state.Plan);
        Assert.False(state.Busy);
        await _jobs.Received(1).QueueAsync(Arg.Is<TabWorkRequest>(r => r.Kind == MailJobKinds.PrepareBriefingCleanup),
            Arg.Any<CancellationToken>());
        await _jobs.DidNotReceive().QueueAsync(Arg.Is<TabWorkRequest>(r => r.Kind == MailJobKinds.ApplyCleanupPlan),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnchangedJobPollDoesNotKeepBriefingBusyWithAnotherRead()
    {
        // Arrange
        var pending = new TaskCompletionSource<InboxBriefing?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inputs.ReadAsync(Work, Arg.Any<CancellationToken>()).Returns(pending.Task);
        var job = Job("refresh", WorkItemStatus.Completed, MailJobKinds.DigestInboxBriefing);
        using var state = CreateState();
        var load = state.SetInputsAsync(Owner, Work, [job with { Summaries = [new("briefing", "Inbox", "Ready")] }]);

        // Act
        var busyDuringRead = state.Busy;
        await state.SetInputsAsync(Owner, Work, [job with { Summaries = [new("briefing", "Inbox", "Ready")] }]);
        pending.SetResult(_sample.Briefing);
        await load;

        // Assert
        Assert.True(busyDuringRead);
        Assert.False(state.Busy);
        await _inputs.Received(1).ReadAsync(Work, Arg.Any<CancellationToken>());
    }

    private InboxBriefingState CreateState() => new(_inputs, _jobs, _failures, NullLogger.Instance);

    private WorkItemProgress Job(string id, WorkItemStatus status, JobKind kind) =>
        new(id, "mail", "Inbox briefing", status, status == WorkItemStatus.Completed ? 100 : 0,
            status.ToString(), _sample.Briefing.GeneratedAtUtc, [], [], kind, Work);
}
