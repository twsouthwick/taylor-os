using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Fakes;

namespace TayOs.Calendar.Tests;

/// <summary>Composes <c>AddCalendar()</c> for one opened owner, with in-memory calendar settings and a scripted provider.</summary>
internal sealed class CalendarTestHost : IAsyncDisposable
{
    public static readonly DateTimeOffset Now = new(2026, 8, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly TayOsTestHost _host = new();
    private readonly InMemoryAccountGrants _grants = new();
    private readonly AccountProviderKind _kind = new("fake-calendar", "Synthetic calendar") { CalendarLabel = "Synthetic" };
    private TayOsTestHost.OpenedUser _user = null!;

    private CalendarTestHost(Guid owner)
    {
        Owner = owner;
        Store = new(owner, Clock);
    }

    public Guid Owner { get; }
    public FakeTimeProvider Clock { get; } = new(Now);
    public InMemoryCalendarStore Store { get; }
    public InMemorySharedCache Cache { get; } = new();
    public FakeCalendar Provider { get; } = new();
    public InMemoryOwnerChanges Changes => _host.Changes;
    public ITayOsUser User => _user;
    public ICalendarAgenda Agenda => _user.CalendarAgenda;

    public static async Task<CalendarTestHost> CreateAsync()
    {
        var test = new CalendarTestHost(Guid.NewGuid());
        try
        {
            test._host.With<ICalendarStore>(test.Store)
                .With<ISharedCache>(test.Cache)
                .With<TimeProvider>(test.Clock)
                .With<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
                .With<IJobStateStore>(Substitute.For<IJobStateStore>())
                .Configure(builder => builder.AddCalendar());
            test._user = await test._host.OpenUserAsync(test.Owner,
                features => features.Set<IUserAccountGrants>(test._grants));
            return test;
        }
        catch
        {
            await test.DisposeAsync();
            throw;
        }
    }

    /// <summary>Connects an account whose provider reads and changes calendars.</summary>
    public string Connect(string alias)
    {
        Bind(alias, Store.Connect(alias, $"{alias} account", _kind.Id).Revision, writes: true);
        return alias;
    }

    /// <summary>Rebinds the same grant to an account whose provider no longer offers calendar changes.</summary>
    public void RemoveCalendarChanges(string alias) =>
        Bind(alias, Store.ReadConnectionAsync(alias, default).Result!.Revision, writes: false);

    private void Bind(string alias, Guid revision, bool writes)
    {
        var account = Substitute.For<IConnectedAccount>();
        var features = new FeatureCollection();
        features.Set<ICalendarReadFeature>(Provider);
        if (writes)
            features.Set<ICalendarWriteFeature>(Provider);
        account.Alias.Returns(alias);
        account.Provider.Returns(_kind);
        account.DisplayName.Returns($"{alias} account");
        account.Features.Returns(features);
        _grants.Set(alias, revision, account);
        _user.Features.SetKeyed<IConnectedAccount>(alias, account);
    }

    /// <summary>Replaces the account's grant with a new revision, as reconnecting it in Accounts does.</summary>
    public void Reconnect(string alias)
    {
        var account = _user.Account(alias) ?? throw new InvalidOperationException($"{alias} isn't connected.");
        _grants.Set(alias, Store.Connect(alias, account.DisplayName, _kind.Id).Revision, account);
    }

    /// <summary>Keeps the grant but unregisters its provider, as removing it from configuration does.</summary>
    public async Task RemoveProviderAsync(string alias) =>
        _grants.Set(alias, (await Store.ReadConnectionAsync(alias, default))!.Revision, null);

    public static TabWorkRequest Sync(string alias) =>
        new(Guid.NewGuid().ToString("N"), "Calendar", "Refresh", Kind: CalendarJobs.Sync, ConnectionAlias: alias);

    public static TabWorkRequest Preview(CalendarChangeRequest change) =>
        new(Guid.NewGuid().ToString("N"), "Calendar", "Preview", Kind: CalendarJobKinds.PreviewCalendarChanges,
            ConnectionAlias: change.Destination.Connection) { Input = change };

    public static TabWorkRequest Apply(Guid previewId) =>
        new(Guid.NewGuid().ToString("N"), "Calendar", "Apply", Kind: CalendarJobKinds.ApplyCalendarChanges, PreviewJobId: previewId);

    /// <summary>
    /// Runs a queued request as the owner's job on <paramref name="alias"/>, with its registered payload. A completed
    /// preview is recorded as completed, as the worker does.
    /// </summary>
    public async Task<CalendarJobRun> RunAsync(TabWorkRequest request, string alias, Guid? jobId = null, ILogger? log = null,
        TayOsTestHost.OpenedUser? owner = null, CancellationToken ct = default)
    {
        var user = owner ?? _user;
        var kind = request.Kind;
        var registration = user.Services.GetServices<JobRegistration>().Single(job => job.Kind == kind);
        var payload = registration.CreatePayload(request) ?? JsonSerializer.Serialize(new DashboardJobPayload("Calendar", request.Title, null));
        var id = jobId ?? Guid.NewGuid();
        var attempt = new Attempt(new(id, Guid.NewGuid(), kind, 1, alias, new(user.Id, id, Guid.NewGuid())), user,
            registration.Connection, log);
        var outcome = await registration.RunAsync(user.Services.GetRequiredService<IJobHandlerResolver>(), payload, attempt, ct);
        if (kind == CalendarJobKinds.PreviewCalendarChanges)
            Store.CompletePreview(id);
        return new(id, outcome, attempt.Reports);
    }

    /// <summary>
    /// Opens another owner on the same host. The registered store still holds the first owner's data, as a store that
    /// returned another owner's rows would.
    /// </summary>
    public Task<TayOsTestHost.OpenedUser> OpenOtherOwnerAsync() =>
        _host.OpenUserAsync(Guid.NewGuid(), features => features.Set<IUserAccountGrants>(_grants));

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private sealed class Attempt(JobInfo job, ITayOsUser user, JobConnection connection, ILogger? log)
        : JobContext(job, user, connection, 0, 0, log)
    {
        public List<JobResult> Reports { get; } = [];

        public override JobResult? PartialResult => null;

        protected override Task<bool> SaveCheckpointAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken)
        {
            Reports.Add(partialResult);
            return Task.FromResult(true);
        }

        protected override Task<bool> SaveWriteReceiptAsync(int checkpoint, int progress, string message, JobResult partialResult,
            CancellationToken cancellationToken)
        {
            Reports.Add(partialResult);
            return Task.FromResult(true);
        }
    }
}

internal sealed record CalendarJobRun(Guid Id, JobOutcome Outcome, IReadOnlyList<JobResult> Reports)
{
    public string[] Steps => [.. Outcome.Result.Summaries.Select(step => step.Value)];
}

/// <summary>A provider that reads one calendar and previews three changes, recording each write it sends.</summary>
internal sealed class FakeCalendar : ICalendarReadFeature, ICalendarWriteFeature
{
    public Exception? ReadFailure { get; set; }
    public bool EventChanged { get; set; }
    public bool SawPreviewSource { get; private set; }
    public List<string> Writes { get; } = [];

    /// <summary>Runs after a write is sent, while its guard is held.</summary>
    public Func<CalendarChange, Task>? AfterWrite { get; set; }

    /// <summary>Runs after a successful read, before the refresh is saved.</summary>
    public Action? AfterRead { get; set; }

    public Task<ProviderCalendar[]> ReadCalendarsAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        if (ReadFailure is { } error)
            return Task.FromException<ProviderCalendar[]>(error);
        AfterRead?.Invoke();
        return Task.FromResult<ProviderCalendar[]>([new("primary", "Primary", [])]);
    }

    public Task<CalendarChangeSet> PreviewAsync(CalendarChangeRequest request, ICalendarWriteFeature? source, CancellationToken ct)
    {
        SawPreviewSource |= source is not null;
        return Task.FromResult(new CalendarChangeSet("Destination", "Source",
            [new("first", "Add", EventChanged ? "Changed" : "First", ""), new("second", "Add", "Second", ""), new("third", "Add", "Third", "")],
            []));
    }

    public async Task<string?> ApplyAsync(CalendarSelection destination, CalendarChange change, IReadOnlyDictionary<string, string> created,
        Func<CancellationToken, Task<IAsyncDisposable>> beforeWrite, CancellationToken ct)
    {
        await using var guard = await beforeWrite(ct);
        Writes.Add(change.Key);
        if (AfterWrite is not null)
            await AfterWrite(change);
        return change.Key;
    }
}
