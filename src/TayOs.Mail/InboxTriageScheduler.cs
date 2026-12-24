using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace TayOs.Mail;

/// <summary>Wakes the triage scheduler early. A missed pulse only delays scheduling until the next poll.</summary>
internal sealed class InboxTriageWake : IJobCompletionObserver
{
    private readonly Channel<bool> _channel = Channel.CreateBounded<bool>(1);

    public void Pulse() => _channel.Writer.TryWrite(true);

    /// <summary>A finished sync can make triage due, and a finished triage can leave more to do.</summary>
    public void OnCompleted(Guid ownerId, JobKind kind, string? alias)
    {
        if (kind == MailJobKinds.SyncInbox || kind == MailJobKinds.TriageInbox)
        {
            Pulse();
        }
    }

    public async Task WaitAsync(TimeSpan pollInterval, TimeProvider time, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(pollInterval, time);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await _channel.Reader.ReadAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // PostgreSQL may have changed without a local signal.
        }
    }
}

/// <summary>
/// Queues automatic Inbox triage for mailboxes whose owner consented and whose latest sync hasn't been triaged. It wakes
/// when a sync or triage completes or triage is turned on, and never reads mail itself.
/// </summary>
internal sealed class InboxTriageScheduler(
    IOwnerScopeFactory scopes,
    InboxTriageWake wake,
    TimeProvider time,
    ITransientFailureDetector failures,
    ILogger<InboxTriageScheduler> logger) : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            do
            {
                var next = wake.WaitAsync(Poll, time, stoppingToken);
                try
                {
                    await EnqueuePendingAsync(stoppingToken);
                }
                catch (Exception ex) when (failures.IsTransient(ex) && !stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not schedule Inbox triage; trying again later.");
                }
                await next;
            }
            while (!stoppingToken.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public async Task<int> EnqueuePendingAsync(CancellationToken ct)
    {
        IReadOnlyList<(Guid Owner, string Alias)> pending;
        await using (var system = await scopes.CreateSystemScopeAsync())
        await using (var db = await system.ServiceProvider.GetRequiredService<ISystemDbContextFactory>().CreateDbContextAsync(ct))
        {
            // Only schedule identifiers cross scopes; admission rechecks consent under the owner lock.
            var platform = system.ServiceProvider.GetRequiredService<MailPlatform>();
            var candidates = await InboxTriageStore.Due(db, platform).Select(s => new { s.OwnerId, s.MailboxAlias }).ToArrayAsync(ct);
            pending = candidates.Select(s => (s.OwnerId, s.MailboxAlias)).ToArray();
        }

        var queued = 0;
        foreach (var (owner, alias) in pending)
        {
            try
            {
                await using var userScope = await scopes.CreateOwnerScopeAsync(owner, ct);
                await userScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>()
                    .QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "mail",
                        "Automatic Inbox triage", Kind: MailJobKinds.TriageInbox, ConnectionAlias: alias), ct);
                queued++;
            }
            catch (InboxTriageNotDueException)
            {
                // The pending sweep completed or changed after the scheduler listed it.
            }
        }
        return queued;
    }
}

internal sealed class InboxSyncOptions
{
    public bool ScheduleEnabled { get; set; } = true;
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Reads the "InboxSync" settings. A value that doesn't parse is a configuration error.</summary>
    public static InboxSyncOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("InboxSync");
        var options = new InboxSyncOptions();
        if (section[nameof(ScheduleEnabled)] is { } enabled)
        {
            options.ScheduleEnabled = bool.TryParse(enabled, out var value) ? value
                : throw new InvalidOperationException("InboxSync:ScheduleEnabled must be true or false.");
        }
        if (section[nameof(Interval)] is { } interval)
        {
            options.Interval = TimeSpan.TryParse(interval, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value
                : throw new InvalidOperationException("InboxSync:Interval must be a time span, such as 00:15:00.");
        }
        return options;
    }
}

internal static class InboxSyncRegistration
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Registers Inbox sync and triage, schedules sync for every account with <see cref="IInboxChangesFeature"/> and
        /// automatic triage after it, from the "InboxSync" settings.
        /// </summary>
        internal ITayOsBuilder AddInboxSync()
        {
            var services = builder.Builder.Services;
            var options = InboxSyncOptions.Read(builder.Builder.Configuration);
            if (options.Interval < AccountSyncSchedule.MinimumInterval)
            {
                throw new InvalidOperationException("Inbox sync requires an interval of at least one minute.");
            }

            services.TryAddSingleton<InboxTriageWake>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IJobCompletionObserver, InboxTriageWake>(
                sp => sp.GetRequiredService<InboxTriageWake>()));
            services.TryAddScoped<InboxTriageStore>();
            services.TryAddScoped<IInboxTriage>(provider => provider.GetRequiredService<InboxTriageStore>());
            services.TryAddScoped<InboxTriageInference>();
            // SyncInbox reads connected Inboxes read-only into local storage. A manual or scheduled sync, or automatic triage,
            // is acknowledged as the connection's active one.
            services.AddJob<DashboardJobPayload, SyncInboxJobHandler>(MailJobKinds.SyncInbox, replaySafe: true,
                coalescing: JobCoalescing.SameKindAndConnection);
            // The triage consent promises that prompts aren't saved, so its Copilot sessions aren't journaled.
            services.AddJob<JobPayload<Guid>, InboxTriageJob>(MailJobKinds.TriageInbox, replaySafe: true,
                coalescing: JobCoalescing.SameKindAndConnection, recordCopilotSessions: false,
                readPayload: json => JobPayload<Guid>.Read(json, "InboxTriageConsentId"));
            if (options.ScheduleEnabled)
            {
                services.AddAccountSync<IInboxChangesFeature>(MailJobKinds.SyncInbox, options.Interval, "mail", "Scheduled Inbox sync");
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, InboxTriageScheduler>());
            }
            return builder;
        }
    }
}
