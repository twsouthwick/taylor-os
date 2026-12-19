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
        _inputs.MailboxesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(call => _sample.MailboxesAsync(call.Arg<Guid>(), call.Arg<CancellationToken>()));
        _inputs.ReadAsync(Owner, Work, Arg.Any<CancellationToken>()).Returns(_sample.Briefing);
        _failures.IsTransient(Arg.Any<TimeoutException>()).Returns(true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingOwnerOrInputMailboxDiscardsLateBriefing(bool changeOwner)
    {
        var pending = new TaskCompletionSource<InboxBriefing?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken oldToken = default;
        _inputs.ReadAsync(Owner, Work, Arg.Any<CancellationToken>()).Returns(call =>
        {
            oldToken = call.Arg<CancellationToken>();
            return pending.Task;
        });
        var nextOwner = changeOwner ? Guid.NewGuid() : Owner;
        var nextAlias = changeOwner ? Work : Personal;
        var current = _sample.Briefing with { JobId = Guid.NewGuid(), Revision = Guid.NewGuid() };
        _inputs.ReadAsync(nextOwner, nextAlias, Arg.Any<CancellationToken>()).Returns(current);
        using var state = CreateState();

        var firstLoad = state.SetInputsAsync(Owner, Work, []);
        Assert.True(state.Busy);
        await state.SetInputsAsync(nextOwner, nextAlias, []);
        pending.SetResult(_sample.Briefing);
        await firstLoad;

        Assert.True(oldToken.IsCancellationRequested);
        Assert.Equal(nextAlias, state.Alias);
        Assert.Same(current, state.Briefing);
        Assert.False(state.Busy);
        await _inputs.DidNotReceive().TriageStatusAsync(Owner, Work, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DisposalCancelsRefreshWithoutPublishingItsLateResult()
    {
        var pending = new TaskCompletionSource<WorkItemProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken refreshToken = default;
        _jobs.QueueAsync(Owner, Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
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
        Assert.True(state.Busy);
        await state.RefreshAsync(NotifyAsync);
        state.Dispose();
        pending.SetResult(Job("refresh", WorkItemStatus.Queued, JobKind.DigestInboxBriefing));
        await refresh;

        Assert.True(refreshToken.IsCancellationRequested);
        Assert.Null(state.RefreshStatus);
        Assert.Equal(0, callbacks);
        await _jobs.Received(1).QueueAsync(Owner, Arg.Is<TabWorkRequest>(r => r.ConnectionAlias == Work), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailedLoadKeepsLastBriefingAndNextRefreshRecovers()
    {
        using var state = CreateState();
        await state.SetInputsAsync(Owner, Work, []);
        _inputs.ReadAsync(Owner, Work, Arg.Any<CancellationToken>()).Returns(Task.FromException<InboxBriefing?>(new TimeoutException()));

        await state.SetInputsAsync(Owner, Work, []);

        Assert.Same(_sample.Briefing, state.Briefing);
        Assert.Contains("could not be confirmed", state.Notice);
        Assert.False(state.Busy);
        var recovered = _sample.Briefing with { Revision = Guid.NewGuid() };
        _inputs.ReadAsync(Owner, Work, Arg.Any<CancellationToken>()).Returns(recovered);

        await state.SetInputsAsync(Owner, Work, []);

        Assert.Same(recovered, state.Briefing);
        Assert.Null(state.Notice);
    }

    [Fact]
    public async Task JobCompletionDuringPreviewLookupIsNotDropped()
    {
        var planId = _sample.Plan.Id.ToString();
        var pending = new TaskCompletionSource<WorkItemProgress?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.QueueAsync(Owner, Arg.Any<TabWorkRequest>(), Arg.Any<CancellationToken>())
            .Returns(Job(planId, WorkItemStatus.Queued, JobKind.PrepareBriefingCleanup));
        _jobs.GetByIdAsync(Owner, planId, Arg.Any<CancellationToken>()).Returns(pending.Task);
        _inputs.ReadPlanAsync(Owner, Work, _sample.Plan.Id, Arg.Any<CancellationToken>()).Returns(_sample.Plan);
        using var state = CreateState();
        await state.SetInputsAsync(Owner, Work, []);

        var review = state.ReviewAsync(BriefingCleanupScope.All, false, () => Task.CompletedTask);
        Assert.True(state.Busy);
        await state.SetInputsAsync(Owner, Work, [Job(planId, WorkItemStatus.Completed, JobKind.PrepareBriefingCleanup)]);
        pending.SetResult(Job(planId, WorkItemStatus.Queued, JobKind.PrepareBriefingCleanup));
        await review;

        Assert.Same(_sample.Plan, state.Plan);
        Assert.False(state.Busy);
        await _jobs.Received(1).QueueAsync(Owner, Arg.Is<TabWorkRequest>(r => r.Kind == JobKind.PrepareBriefingCleanup),
            Arg.Any<CancellationToken>());
        await _jobs.DidNotReceive().QueueAsync(Owner, Arg.Is<TabWorkRequest>(r => r.Kind == JobKind.ApplyCleanupPlan),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnchangedJobPollDoesNotKeepBriefingBusyWithAnotherRead()
    {
        var pending = new TaskCompletionSource<InboxBriefing?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inputs.ReadAsync(Owner, Work, Arg.Any<CancellationToken>()).Returns(pending.Task);
        var job = Job("refresh", WorkItemStatus.Completed, JobKind.DigestInboxBriefing);
        using var state = CreateState();

        var load = state.SetInputsAsync(Owner, Work, [job with { Summaries = [new("briefing", "Inbox", "Ready")] }]);
        Assert.True(state.Busy);
        await state.SetInputsAsync(Owner, Work, [job with { Summaries = [new("briefing", "Inbox", "Ready")] }]);
        pending.SetResult(_sample.Briefing);
        await load;

        Assert.False(state.Busy);
        await _inputs.Received(1).ReadAsync(Owner, Work, Arg.Any<CancellationToken>());
    }

    private InboxBriefingState CreateState() => new(_inputs, _jobs, _failures, NullLogger.Instance);

    private WorkItemProgress Job(string id, WorkItemStatus status, JobKind kind) =>
        new(id, "mail", "Inbox briefing", status, status == WorkItemStatus.Completed ? 100 : 0,
            status.ToString(), _sample.Briefing.GeneratedAtUtc, [], [], kind, Work);
}
