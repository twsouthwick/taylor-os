using System.Text.Json;

namespace TayOs.Mail;

internal sealed record BriefingInput(string Id, int ContentVersion, string Sender, string Subject, string Preview,
    BriefingSection Section, bool CanCleanUp, string? FolderName = null);

internal sealed record BriefingSnapshot(Guid GrantRevision, IReadOnlyList<BriefingInput> Messages,
    IReadOnlyDictionary<string, BriefingCorrection> Corrections);

internal interface IInboxBriefingSource
{
    Task<BriefingSnapshot?> ReadInputsAsync(string alias, int limit, CancellationToken ct);
}

internal sealed class InboxBriefingStore(IUserDbContextFactory contexts, ProtectedCache cache, TimeProvider clock,
    MailPlatform platform) : IInboxBriefingSource, IInboxBriefings
{
    public async Task<IReadOnlyList<InboxMailboxView>> MailboxesAsync(CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await InboxQueries.ReadMailboxesAsync(db, platform, ct, requireMail: true);
    }

    public async Task<BriefingSnapshot?> ReadInputsAsync(string alias, int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var owner = db.RequiredOwnerId;
        await ReconcileLegacyCorrectionsAsync(db, cache, platform, clock, alias, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var grant = await ReadGrantAsync(db, platform, alias, ct);
        if (grant is null)
        {
            return null;
        }
        var job = await Latest(db, platform, alias).FirstOrDefaultAsync(ct);
        var corrections = new Dictionary<string, BriefingCorrection>(StringComparer.Ordinal);
        if (job is not null && platform.TryReadResult(job, out var result)
            && result?.InboxBriefing is { } saved && saved.GrantRevision == grant && saved.Corrections.Count > 0)
        {
            var ids = saved.Corrections.Keys.ToArray();
            var versions = await db.InboxMessages.AsNoTracking().Where(m => m.MailboxAlias == alias && ids.Contains(m.ProviderMessageId))
                .Select(m => new { m.ProviderMessageId, m.ContentVersion, m.Attention, m.HandledAtUtc }).ToListAsync(ct);
            foreach (var message in versions)
            {
                var correction = saved.Corrections[message.ProviderMessageId];
                if (correction.ContentVersion == message.ContentVersion)
                {
                    var section = correction.Section switch
                    {
                        BriefingSection.Handled when message.HandledAtUtc is not null => BriefingSection.Handled,
                        BriefingSection.NeedsYou when InboxMessageView.NeedsAttention(message.Attention) => BriefingSection.NeedsYou,
                        BriefingSection.Fyi when message.Attention == MailCategory.NotForMe => BriefingSection.Fyi,
                        _ => (BriefingSection?)null
                    };
                    corrections[message.ProviderMessageId] = correction with { Section = section };
                }
            }
        }

        var eligible = CleanupEligibility.Eligible(db, platform, alias, null);
        var rows = await InboxQueries.WithEffectiveAttention(db, platform, db.InboxMessages.AsNoTracking()
                .Where(m => m.MailboxAlias == alias && m.HandledAtUtc == null))
            .OrderByDescending(row => row.Category != null && row.Category != MailCategory.None && row.Category != MailCategory.NotForMe)
            .ThenByDescending(row => row.Message.ReceivedAtUtc).ThenBy(row => row.Message.ProviderMessageId).Take(limit)
            .Select(row => new
            {
                row.Message.ProviderMessageId, row.Message.ContentVersion, row.Message.Sender, row.Message.Subject,
                row.Message.Preview, row.Message.FolderName, row.Category, row.Message.Suggestion,
                Eligible = eligible.Any(e => e.ProviderMessageId == row.Message.ProviderMessageId)
            }).ToListAsync(ct);
        await transaction.CommitAsync(ct);
        return new(grant.Value, rows.Select(m => new BriefingInput(m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject,
            InboxStore.ReadPreview(cache, owner, alias, m.ProviderMessageId, m.Preview),
            InboxMessageView.NeedsAttention(m.Category) ? BriefingSection.NeedsYou
                : m.Eligible && m.Suggestion == MailSuggestion.Delete ? BriefingSection.Junk : BriefingSection.Fyi,
            m.Eligible && m.Suggestion is MailSuggestion.Archive or MailSuggestion.Delete, m.FolderName)).ToArray(), corrections);
    }

    public Task<InboxBriefing?> ReadAsync(string alias, CancellationToken ct) => ReadAsync(alias, reconcileLegacy: true, ct);

    internal Task<InboxBriefing?> ReadSavedAsync(string alias, CancellationToken ct) => ReadAsync(alias, reconcileLegacy: false, ct);

    private async Task<InboxBriefing?> ReadAsync(string alias, bool reconcileLegacy, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        if (reconcileLegacy)
        {
            await ReconcileLegacyCorrectionsAsync(db, cache, platform, clock, alias, ct);
        }
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var briefing = await AutomaticStateAsync(db, platform, alias, ct) is { } automatic
            ? await ReadAutomaticAsync(db, cache, platform, automatic, ct) : await ReadManualAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
        return briefing;
    }

    public async Task<InboxDigestSummary?> ReadDigestAsync(string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var messages = AutomaticMessages(db);
        var total = await InboxTriageStore.CurrentReports(db, platform).Where(s => s.MailboxAlias == alias)
            .Select(s => (int?)messages.Count(m => m.MailboxAlias == s.MailboxAlias)).SingleOrDefaultAsync(ct);
        if (total is { } triaged)
        {
            return new(true, triaged);
        }

        await ReconcileLegacyCorrectionsAsync(db, cache, platform, clock, alias, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var manual = await ReadManualAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
        return manual is null ? null : new(false, manual.Messages.Count,
            manual.Messages.Count(m => m.Section == BriefingSection.Fyi), manual.Messages.Count(m => m.Section == BriefingSection.Junk));
    }

    public async Task<InboxBriefing?> ReadAutomaticPageAsync(string alias, int offset, int count, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var page = await AutomaticStateAsync(db, platform, alias, ct) is { } automatic
            ? await ReadAutomaticAsync(db, cache, platform, automatic, ct, offset, count) : null;
        await transaction.CommitAsync(ct);
        return page;
    }

    private async Task<InboxBriefing?> ReadManualAsync(TayOsDbContextBase db, string alias, CancellationToken ct)
    {
        var job = await Latest(db, platform, alias).FirstOrDefaultAsync(ct);
        if (job is null)
        {
            return null;
        }
        if (!platform.TryReadResult(job, out var saved) || saved?.InboxBriefing is not { } result)
        {
            throw new InvalidOperationException("The saved Inbox briefing is unreadable. Refresh the briefing.");
        }
        if (result.GrantRevision != await ReadGrantAsync(db, platform, alias, ct))
        {
            return null;
        }
        var current = await CurrentMessages(db, alias, result)
            .Select(m => new { m.ProviderMessageId, m.ContentVersion, m.Attention })
            .ToDictionaryAsync(m => m.ProviderMessageId, ct);
        return result with
        {
            Messages = result.Messages.Where(m => current.TryGetValue(m.Id, out var row) && row.ContentVersion == m.ContentVersion)
                .Select(m => WithSavedAttention(m, current[m.Id].Attention)).ToArray()
        };
    }

    public async Task<bool> UpdateAsync(string alias, Guid revision,
        Func<InboxBriefing, InboxBriefing?> update, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var owner = db.RequiredOwnerId;
        await ReconcileLegacyCorrectionsAsync(db, cache, platform, clock, alias, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        if (await AutomaticStateAsync(db, platform, alias, ct) is { } automatic)
        {
            var briefing = await ReadAutomaticAsync(db, cache, platform, automatic, ct);
            if (briefing.Revision != revision || update(briefing) is not { } changedAutomatic) return false;
            var automaticRows = await CurrentMessages(db, alias, briefing).ToDictionaryAsync(m => m.ProviderMessageId, ct);
            var automaticCorrections = new Dictionary<string, BriefingCorrection>(briefing.Corrections, StringComparer.Ordinal);
            SaveEdits(automaticCorrections, briefing, changedAutomatic, automaticRows, raw: null);
            InboxTriageStore.SaveCorrections(cache, automatic, automaticCorrections);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
        if (await platform.Jobs(db).AnyAsync(j => j.Kind == MailJobKinds.DigestInboxBriefing && j.ConnectionAlias == alias
            && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running), ct))
        {
            return false;
        }
        var job = await Latest(db, platform, alias).FirstOrDefaultAsync(ct);
        if (job is null || !platform.TryReadResult(job, out var result) || result?.InboxBriefing is not { } current
            || current.Revision != revision || current.GrantRevision != await ReadGrantAsync(db, platform, alias, ct))
        {
            return false;
        }
        var rows = await CurrentMessages(db, alias, current).ToDictionaryAsync(m => m.ProviderMessageId, ct);
        var visible = current with
        {
            Messages = current.Messages.Where(m => rows.TryGetValue(m.Id, out var row) && row.ContentVersion == m.ContentVersion)
                .Select(m => WithSavedAttention(m, rows[m.Id].Attention)).ToArray()
        };
        if (update(visible) is not { } changed)
        {
            return false;
        }

        var corrections = new Dictionary<string, BriefingCorrection>(current.Corrections, StringComparer.Ordinal);
        var messages = current.Messages.ToDictionary(m => m.Id, StringComparer.Ordinal);
        SaveEdits(corrections, visible, changed, rows, messages);
        await db.SaveChangesAsync(ct);
        await platform.JobStore.SetResultAsync(db, job.Id, result with { InboxBriefing = current with
            {
                Messages = current.Messages.Select(m => messages[m.Id]).ToArray(),
                Revision = Guid.NewGuid(), Corrections = corrections, UsesSavedDispositions = true
            } }, ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private void SaveEdits(Dictionary<string, BriefingCorrection> corrections, InboxBriefing visible,
        InboxBriefing changed, Dictionary<string, InboxMessageRecord> rows, Dictionary<string, BriefingMessage>? raw)
    {
        foreach (var (before, after) in visible.Messages.Zip(changed.Messages).Where(pair => pair.First != pair.Second))
        {
            var message = raw?.GetValueOrDefault(after.Id) ?? before;
            var edited = message with
            {
                Section = before.Section != after.Section ? after.Section : message.Section,
                Keep = before.Keep != after.Keep ? after.Keep : message.Keep,
                Why = before.Why != after.Why ? after.Why : message.Why,
                Actions = before.Actions != after.Actions ? after.Actions : message.Actions
            };
            if (raw is not null) raw[after.Id] = edited;
            if (before.Section != after.Section)
            {
                var disposition = after.Section switch
                {
                    BriefingSection.Handled => InboxDisposition.Handled,
                    BriefingSection.Fyi => InboxDisposition.NotForMe,
                    BriefingSection.NeedsYou => InboxDisposition.NeedsMe,
                    _ => throw new InvalidOperationException("Unexpected briefing section change.")
                };
                InboxStore.SetDisposition(rows[after.Id], disposition, clock.GetUtcNow());
            }
            var existing = corrections.GetValueOrDefault(after.Id);
            var section = before.Section != after.Section ? after.Section : existing?.Section;
            var done = new HashSet<string>(existing?.DoneActions ?? [], StringComparer.Ordinal);
            foreach (var (prior, next) in before.Actions.Zip(after.Actions).Where(pair => pair.First.Done != pair.Second.Done))
            {
                if (next.Done) done.Add(next.Text);
                else done.Remove(prior.Text);
            }
            var keep = edited.Keep;
            if (section is null && !keep && done.Count == 0)
            {
                corrections.Remove(after.Id);
            }
            else
            {
                corrections[after.Id] = new(after.ContentVersion, section, keep, done.ToArray());
            }
        }
    }

    private static Task<InboxTriageState?> AutomaticStateAsync(TayOsDbContextBase db, MailPlatform platform, string alias,
        CancellationToken ct) =>
        InboxTriageStore.CurrentReports(db, platform).SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);

    internal static async Task<Dictionary<string, BriefingCorrection>> ReadManualCorrectionsAsync(TayOsDbContextBase db,
        MailPlatform platform, string alias, Guid grant, CancellationToken ct)
    {
        var job = await Latest(db, platform, alias).FirstOrDefaultAsync(ct);
        if (job is not null && platform.TryReadResult(job, out var result)
            && result?.InboxBriefing is { } briefing && briefing.GrantRevision == grant)
        {
            return new(briefing.Corrections, StringComparer.Ordinal);
        }
        return new(StringComparer.Ordinal);
    }

    private static IQueryable<InboxMessageRecord> AutomaticMessages(TayOsDbContextBase db) =>
        db.InboxMessages.AsNoTracking().Where(m => m.HandledAtUtc == null && m.Triage != null);

    private static async Task<InboxBriefing> ReadAutomaticAsync(TayOsDbContextBase db, ProtectedCache cache, MailPlatform platform,
        InboxTriageState state,
        CancellationToken ct, int offset = 0, int? count = null)
    {
        var alias = state.MailboxAlias;
        var eligible = CleanupEligibility.Eligible(db, platform, alias, null);
        IQueryable<InboxMessageRecord> messagesToRead = AutomaticMessages(db).Where(m => m.MailboxAlias == alias)
            .OrderByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId);
        if (count is { } limit) messagesToRead = messagesToRead.Skip(offset).Take(limit);
        var rows = await messagesToRead
            .Select(m => new
            {
                Message = m,
                CanCleanUp = eligible.Any(e => e.ProviderMessageId == m.ProviderMessageId)
                    && (m.Suggestion == MailSuggestion.Archive || m.Suggestion == MailSuggestion.Delete)
            }).ToArrayAsync(ct);
        var corrections = InboxTriageStore.ReadCorrections(cache, state) ?? new(StringComparer.Ordinal);
        var messages = new List<BriefingMessage>(rows.Length);
        foreach (var row in rows)
        {
            var m = row.Message;
            if (InboxTriageStore.ReadTriage(cache, state.OwnerId, m, state.GrantRevision) is not { } triage) continue;
            var stale = m.TriageStale || triage.Version != m.ContentVersion;
            var correction = corrections.GetValueOrDefault(m.ProviderMessageId);
            var actions = triage.Actions.Select(text => new BriefingAction(text,
                correction?.DoneActions.Contains(text, StringComparer.Ordinal) == true)).ToList();
            actions.AddRange((correction?.DoneActions ?? []).Except(triage.Actions, StringComparer.Ordinal).Select(text => new BriefingAction(text, true)));
            var message = new BriefingMessage(m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject,
                triage.Section, triage.Section, triage.Summary, triage.Why, actions, !stale && row.CanCleanUp, correction?.Keep == true)
                { Stale = stale, FolderName = m.FolderName };
            messages.Add(m.Attention is MailCategory.NotForMe or MailCategory.NeedsMe ? WithSavedAttention(message, m.Attention) : message);
        }
        return new(state.ReportId!.Value, state.Revision, state.GrantRevision, state.ReportedAtUtc!.Value, messages, [], 0)
            { UsesSavedDispositions = true, Automatic = true, Corrections = corrections };
    }

    private static IQueryable<InboxMessageRecord> CurrentMessages(TayOsDbContextBase db, string alias, InboxBriefing briefing)
    {
        var ids = briefing.Messages.Select(m => m.Id).ToArray();
        return db.InboxMessages.Where(m => m.MailboxAlias == alias && m.HandledAtUtc == null && ids.Contains(m.ProviderMessageId));
    }

    private static BriefingMessage WithSavedAttention(BriefingMessage message, MailCategory? attention) =>
        attention == MailCategory.NotForMe
            ? message with { Section = BriefingSection.Fyi, Keep = true, KeepLocked = true, CanCleanUp = false, Why = "You marked this as not for you." }
            : InboxMessageView.NeedsAttention(attention)
                ? message with
                {
                    Section = BriefingSection.NeedsYou,
                    Why = attention == MailCategory.NeedsMe ? "You marked this as needing you."
                        : message.Section == BriefingSection.NeedsYou ? message.Why : "Marked as needing you in the saved Inbox."
                }
                : message.Section is BriefingSection.NeedsYou or BriefingSection.Handled
                    ? message with { Section = BriefingSection.Fyi, Keep = true, KeepLocked = true, CanCleanUp = false, Why = "" }
                    : message;

    // Older briefings stored dispositions only in the protected job result. Copy the current corrections once, before
    // Inbox reads and cleanup rely on the shared row. Sync and interactive writes serialize on the same owner lock.
    internal static async Task ReconcileLegacyCorrectionsAsync(TayOsDbContextBase db, ProtectedCache cache,
        MailPlatform platform, TimeProvider clock, string? alias, CancellationToken ct)
    {
        if (!await HasPendingLegacyCorrectionsAsync(db, platform, alias, ct))
        {
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockUserAsync(ct);
        await ReconcileLegacyCorrectionsLockedAsync(db, cache, platform, clock, alias, ct);
        await transaction.CommitAsync(ct);
    }

    internal static Task<bool> HasPendingLegacyCorrectionsAsync(TayOsDbContextBase db, MailPlatform platform, CancellationToken ct) =>
        HasPendingLegacyCorrectionsAsync(db, platform, null, ct);

    private static async Task<bool> HasPendingLegacyCorrectionsAsync(TayOsDbContextBase db, MailPlatform platform,
        string? alias, CancellationToken ct) =>
        (await LatestForConnectedMailboxes(db, platform, alias).ToArrayAsync(ct))
            .Any(job => PendingCorrections(platform, job) is not null);

    internal static async Task ReconcileLegacyCorrectionsLockedAsync(TayOsDbContextBase db, ProtectedCache cache,
        MailPlatform platform, TimeProvider clock, string? alias, CancellationToken ct)
    {
        var updated = new List<(Guid Job, JobResult Result)>();
        var jobs = await LatestForConnectedMailboxes(db, platform, alias).ToArrayAsync(ct);
        foreach (var job in jobs)
        {
            if (job.ConnectionAlias is not { } mailbox
                || PendingCorrections(platform, job) is not { InboxBriefing: { } briefing } result)
            {
                continue;
            }

            if (briefing.GrantRevision == await ReadGrantAsync(db, platform, mailbox, ct))
            {
                var ids = briefing.Corrections.Keys.ToArray();
                var rows = await db.InboxMessages.Where(m => m.MailboxAlias == mailbox && ids.Contains(m.ProviderMessageId)
                    && m.HandledAtUtc == null && m.Attention != MailCategory.NotForMe && m.Attention != MailCategory.NeedsMe).ToArrayAsync(ct);
                var at = clock.GetUtcNow();
                foreach (var row in rows)
                {
                    var correction = briefing.Corrections[row.ProviderMessageId];
                    var disposition = correction.Section switch
                    {
                        BriefingSection.Handled => InboxDisposition.Handled,
                        BriefingSection.Fyi => InboxDisposition.NotForMe,
                        BriefingSection.NeedsYou => InboxDisposition.NeedsMe,
                        _ => (InboxDisposition?)null
                    };
                    if (disposition is { } value && correction.ContentVersion == row.ContentVersion)
                    {
                        InboxStore.SetDisposition(row, value, at);
                    }
                }
            }
            updated.Add((job.Id, result with { InboxBriefing = briefing with { UsesSavedDispositions = true } }));
        }
        if (updated.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            foreach (var (job, result) in updated)
            {
                await platform.JobStore.SetResultAsync(db, job, result, ct);
            }
        }
    }

    private static JobResult? PendingCorrections(MailPlatform platform, JobState job) =>
        platform.TryReadResult(job, out var result)
        && result?.InboxBriefing is { UsesSavedDispositions: false } briefing
        && briefing.Corrections.Values.Any(c => c.Section is BriefingSection.Handled or BriefingSection.Fyi or BriefingSection.NeedsYou)
            ? result : null;

    private static IQueryable<JobState> LatestForConnectedMailboxes(TayOsDbContextBase db, MailPlatform platform, string? alias)
    {
        var jobs = CompletedBriefings(db, platform).Where(j => alias == null || j.ConnectionAlias == alias);
        var sequences = jobs.GroupBy(j => j.ConnectionAlias).Select(group => group.Max(j => j.Sequence));
        var mailboxes = platform.Mailboxes(db);
        return jobs.Where(j => sequences.Contains(j.Sequence) && mailboxes.Any(a => a.Alias == j.ConnectionAlias));
    }

    internal static async Task<InboxBriefing?> ReadCurrentAsync(TayOsDbContextBase db, ProtectedCache cache, MailPlatform platform,
        string alias,
        BriefingCleanupRequest request, CancellationToken ct)
    {
        if (await AutomaticStateAsync(db, platform, alias, ct) is { } automatic)
        {
            return automatic.ReportId == request.BriefingId && automatic.Revision == request.Revision
                ? await ReadAutomaticAsync(db, cache, platform, automatic, ct) : null;
        }
        var job = await Latest(db, platform, alias).FirstOrDefaultAsync(ct);
        return job?.Id == request.BriefingId && platform.TryReadResult(job, out var result)
            && result?.InboxBriefing is { } briefing && briefing.Revision == request.Revision
            && briefing.GrantRevision == await ReadGrantAsync(db, platform, alias, ct) ? briefing : null;
    }

    internal static IEnumerable<BriefingMessage> Selected(InboxBriefing briefing, BriefingCleanupScope scope) =>
        briefing.Messages.Where(m => m.CanMove && (m.Section == BriefingSection.Fyi && scope is BriefingCleanupScope.All or BriefingCleanupScope.Fyi
            || m.Section == BriefingSection.Junk && scope is BriefingCleanupScope.All or BriefingCleanupScope.Junk));

    internal static async Task<bool> IsCurrentPreviewAsync(TayOsDbContextBase db, ProtectedCache? cache, MailPlatform platform,
        JobState preview, CancellationToken ct) =>
        cache is not null && preview.ConnectionAlias is { } alias
        && JsonSerializer.Deserialize<DashboardJobPayload>(preview.Payload)?.BriefingCleanup is { } request
        && await ReadCurrentAsync(db, cache, platform, alias, request, ct) is not null;

    internal static async Task<bool> IsCurrentPlanAsync(TayOsDbContextBase db, ProtectedCache? cache, MailPlatform platform,
        Guid planId, CancellationToken ct)
    {
        var preview = await platform.Jobs(db).SingleOrDefaultAsync(j => j.Id == planId, ct);
        return preview?.Kind == MailJobKinds.PrepareBriefingCleanup && await IsCurrentPreviewAsync(db, cache, platform, preview, ct);
    }

    private static IOrderedQueryable<JobState> Latest(TayOsDbContextBase db, MailPlatform platform, string alias) =>
        CompletedBriefings(db, platform).Where(j => j.ConnectionAlias == alias).OrderByDescending(j => j.Sequence);

    private static IQueryable<JobState> CompletedBriefings(TayOsDbContextBase db, MailPlatform platform) =>
        platform.Jobs(db).Where(j => j.Kind == MailJobKinds.DigestInboxBriefing && j.Status == WorkItemStatus.Completed);

    private static Task<Guid?> ReadGrantAsync(TayOsDbContextBase db, MailPlatform platform, string alias, CancellationToken ct) =>
        platform.Mailboxes(db).Where(a => a.Alias == alias)
            .Select(a => (Guid?)a.Revision).SingleOrDefaultAsync(ct);
}
