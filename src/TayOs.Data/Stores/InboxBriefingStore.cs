using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record BriefingInput(string Id, int ContentVersion, string Sender, string Subject, string Preview,
    BriefingSection Section, bool CanCleanUp);

internal sealed record BriefingSnapshot(Guid GrantRevision, IReadOnlyList<BriefingInput> Messages,
    IReadOnlyDictionary<string, BriefingCorrection> Corrections);

internal interface IInboxBriefingSource
{
    Task<BriefingSnapshot?> ReadInputsAsync(Guid owner, string alias, int limit, CancellationToken ct);
}

internal sealed class InboxBriefingStore(OwnerScopedDbContextFactory contexts, ProtectedCache cache, TimeProvider clock) : IInboxBriefingSource
{
    public async Task<IReadOnlyList<InboxMailboxView>> MailboxesAsync(Guid owner, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        return await InboxQueries.ReadMailboxesAsync(db, ct, requireMail: true);
    }

    public async Task<BriefingSnapshot?> ReadInputsAsync(Guid owner, string alias, int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        await ReconcileLegacyCorrectionsAsync(db, owner, cache, clock, alias, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var grant = await ReadGrantAsync(db, alias, ct);
        if (grant is null)
        {
            return null;
        }
        var job = await Latest(db, alias).AsNoTracking().FirstOrDefaultAsync(ct);
        var corrections = new Dictionary<string, BriefingCorrection>(StringComparer.Ordinal);
        if (job is not null && cache.TryReadJobResult(job.ToSnapshot(), out var result)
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

        var eligible = CleanupEligibility.Eligible(db, alias, null);
        var rows = await InboxQueries.WithEffectiveAttention(db, db.InboxMessages.AsNoTracking()
                .Where(m => m.MailboxAlias == alias && m.HandledAtUtc == null))
            .OrderByDescending(row => row.Category != null && row.Category != MailCategory.None && row.Category != MailCategory.NotForMe)
            .ThenByDescending(row => row.Message.ReceivedAtUtc).ThenBy(row => row.Message.ProviderMessageId).Take(limit)
            .Select(row => new
            {
                row.Message.ProviderMessageId, row.Message.ContentVersion, row.Message.Sender, row.Message.Subject,
                row.Message.Preview, row.Category, row.Message.Suggestion,
                Eligible = eligible.Any(e => e.ProviderMessageId == row.Message.ProviderMessageId)
            }).ToListAsync(ct);
        await transaction.CommitAsync(ct);
        return new(grant.Value, rows.Select(m => new BriefingInput(m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject,
            InboxStore.ReadPreview(cache, owner, alias, m.ProviderMessageId, m.Preview),
            InboxMessageView.NeedsAttention(m.Category) ? BriefingSection.NeedsYou
                : m.Eligible && m.Suggestion == MailSuggestion.Delete ? BriefingSection.Junk : BriefingSection.Fyi,
            m.Eligible && m.Suggestion is MailSuggestion.Archive or MailSuggestion.Delete)).ToArray(), corrections);
    }

    public async Task<InboxBriefing?> ReadAsync(Guid owner, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        await ReconcileLegacyCorrectionsAsync(db, owner, cache, clock, alias, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var briefing = await AutomaticStateAsync(db, alias, ct) is { } automatic
            ? await ReadAutomaticAsync(db, cache, automatic, ct) : await ReadManualAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
        return briefing;
    }

    public async Task<InboxDigestSummary?> ReadDigestAsync(Guid owner, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        var messages = AutomaticMessages(db);
        var total = await InboxTriageStore.CurrentReports(db).Where(s => s.MailboxAlias == alias)
            .Select(s => (int?)messages.Count(m => m.MailboxAlias == s.MailboxAlias)).SingleOrDefaultAsync(ct);
        if (total is { } triaged)
        {
            return new(true, triaged);
        }

        await ReconcileLegacyCorrectionsAsync(db, owner, cache, clock, alias, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var manual = await ReadManualAsync(db, alias, ct);
        await transaction.CommitAsync(ct);
        return manual is null ? null : new(false, manual.Messages.Count,
            manual.Messages.Count(m => m.Section == BriefingSection.Fyi), manual.Messages.Count(m => m.Section == BriefingSection.Junk));
    }

    public async Task<InboxBriefing?> ReadAutomaticPageAsync(Guid owner, string alias, int offset, int count, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var page = await AutomaticStateAsync(db, alias, ct) is { } automatic
            ? await ReadAutomaticAsync(db, cache, automatic, ct, offset, count) : null;
        await transaction.CommitAsync(ct);
        return page;
    }

    private async Task<InboxBriefing?> ReadManualAsync(TayOsDbContext db, string alias, CancellationToken ct)
    {
        var job = await Latest(db, alias).AsNoTracking().FirstOrDefaultAsync(ct);
        if (job is null)
        {
            return null;
        }
        if (!cache.TryReadJobResult(job.ToSnapshot(), out var saved) || saved?.InboxBriefing is not { } result)
        {
            throw new InvalidOperationException("The saved Inbox briefing is unreadable. Refresh the briefing.");
        }
        if (result.GrantRevision != await ReadGrantAsync(db, alias, ct))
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

    public async Task<bool> UpdateAsync(Guid owner, string alias, Guid revision,
        Func<InboxBriefing, InboxBriefing?> update, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        await ReconcileLegacyCorrectionsAsync(db, owner, cache, clock, alias, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
        if (await AutomaticStateAsync(db, alias, ct) is { } automatic)
        {
            var briefing = await ReadAutomaticAsync(db, cache, automatic, ct);
            if (briefing.Revision != revision || update(briefing) is not { } changedAutomatic) return false;
            var automaticRows = await CurrentMessages(db, alias, briefing).ToDictionaryAsync(m => m.ProviderMessageId, ct);
            var automaticCorrections = new Dictionary<string, BriefingCorrection>(briefing.Corrections, StringComparer.Ordinal);
            SaveEdits(automaticCorrections, briefing, changedAutomatic, automaticRows, raw: null);
            InboxTriageStore.SaveCorrections(cache, automatic, automaticCorrections);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return true;
        }
        if (await db.Jobs.AnyAsync(j => j.Kind == JobKind.DigestInboxBriefing && j.ConnectionAlias == alias
            && (j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running), ct))
        {
            return false;
        }
        var job = await Latest(db, alias).FirstOrDefaultAsync(ct);
        if (job is null || !cache.TryReadJobResult(job.ToSnapshot(), out var result) || result?.InboxBriefing is not { } current
            || current.Revision != revision || current.GrantRevision != await ReadGrantAsync(db, alias, ct))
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
        job.Result = cache.SealJobResult(owner, job.ExecutionId,
            JsonSerializer.Serialize(result with { InboxBriefing = current with
            {
                Messages = current.Messages.Select(m => messages[m.Id]).ToArray(),
                Revision = Guid.NewGuid(), Corrections = corrections, UsesSavedDispositions = true
            } }));
        await db.SaveChangesAsync(ct);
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

    private static Task<InboxTriageState?> AutomaticStateAsync(TayOsDbContext db, string alias, CancellationToken ct) =>
        InboxTriageStore.CurrentReports(db).SingleOrDefaultAsync(s => s.MailboxAlias == alias, ct);

    internal static async Task<Dictionary<string, BriefingCorrection>> ReadManualCorrectionsAsync(TayOsDbContext db,
        ProtectedCache cache, string alias, Guid grant, CancellationToken ct)
    {
        var job = await Latest(db, alias).AsNoTracking().FirstOrDefaultAsync(ct);
        if (job is not null && cache.TryReadJobResult(job.ToSnapshot(), out var result)
            && result?.InboxBriefing is { } briefing && briefing.GrantRevision == grant)
        {
            return new(briefing.Corrections, StringComparer.Ordinal);
        }
        return new(StringComparer.Ordinal);
    }

    private static IQueryable<InboxMessageRecord> AutomaticMessages(TayOsDbContext db) =>
        db.InboxMessages.AsNoTracking().Where(m => m.HandledAtUtc == null && m.Triage != null);

    private static async Task<InboxBriefing> ReadAutomaticAsync(TayOsDbContext db, ProtectedCache cache, InboxTriageState state,
        CancellationToken ct, int offset = 0, int? count = null)
    {
        var alias = state.MailboxAlias;
        var eligible = CleanupEligibility.Eligible(db, alias, null);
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
                { Stale = stale };
            messages.Add(m.Attention is MailCategory.NotForMe or MailCategory.NeedsMe ? WithSavedAttention(message, m.Attention) : message);
        }
        return new(state.ReportId!.Value, state.Revision, state.GrantRevision, state.ReportedAtUtc!.Value, messages, [], 0)
            { UsesSavedDispositions = true, Automatic = true, Corrections = corrections };
    }

    private static IQueryable<InboxMessageRecord> CurrentMessages(TayOsDbContext db, string alias, InboxBriefing briefing)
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
    internal static async Task ReconcileLegacyCorrectionsAsync(TayOsDbContext db, Guid owner, ProtectedCache cache,
        TimeProvider clock, string? alias, CancellationToken ct)
    {
        var jobs = await LatestForConnectedMailboxes(db, alias).AsNoTracking().ToArrayAsync(ct);
        if (!jobs.Any(job => PendingCorrections(cache, job) is not null))
        {
            return;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
        await ReconcileLegacyCorrectionsLockedAsync(db, owner, cache, clock, alias, ct);
        await transaction.CommitAsync(ct);
    }

    internal static async Task ReconcileLegacyCorrectionsLockedAsync(TayOsDbContext db, Guid owner, ProtectedCache cache,
        TimeProvider clock, string? alias, CancellationToken ct)
    {
        var updated = false;
        var jobs = await LatestForConnectedMailboxes(db, alias).ToArrayAsync(ct);
        foreach (var job in jobs)
        {
            if (job.ConnectionAlias is not { } mailbox
                || PendingCorrections(cache, job) is not { InboxBriefing: { } briefing } result)
            {
                continue;
            }

            if (briefing.GrantRevision == await ReadGrantAsync(db, mailbox, ct))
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
            job.Result = cache.SealJobResult(owner, job.ExecutionId,
                JsonSerializer.Serialize(result with { InboxBriefing = briefing with { UsesSavedDispositions = true } }));
            updated = true;
        }
        if (updated)
        {
            await db.SaveChangesAsync(ct);
        }
    }

    private static JobResult? PendingCorrections(ProtectedCache cache, Job job) =>
        cache.TryReadJobResult(job.ToSnapshot(), out var result)
        && result?.InboxBriefing is { UsesSavedDispositions: false } briefing
        && briefing.Corrections.Values.Any(c => c.Section is BriefingSection.Handled or BriefingSection.Fyi or BriefingSection.NeedsYou)
            ? result : null;

    private static IQueryable<Job> LatestForConnectedMailboxes(TayOsDbContext db, string? alias)
    {
        var jobs = CompletedBriefings(db).Where(j => alias == null || j.ConnectionAlias == alias);
        var sequences = jobs.GroupBy(j => j.ConnectionAlias).Select(group => group.Max(j => j.Sequence));
        return jobs.Where(j => sequences.Contains(j.Sequence) && db.ConnectedAccounts.Any(a => a.ConnectionId == j.ConnectionAlias
            && (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0));
    }

    internal static async Task<InboxBriefing?> ReadCurrentAsync(TayOsDbContext db, ProtectedCache cache, string alias,
        BriefingCleanupRequest request, CancellationToken ct)
    {
        if (await AutomaticStateAsync(db, alias, ct) is { } automatic)
        {
            return automatic.ReportId == request.BriefingId && automatic.Revision == request.Revision
                ? await ReadAutomaticAsync(db, cache, automatic, ct) : null;
        }
        var job = await Latest(db, alias).AsNoTracking().FirstOrDefaultAsync(ct);
        return job?.Id == request.BriefingId && cache.TryReadJobResult(job.ToSnapshot(), out var result)
            && result?.InboxBriefing is { } briefing && briefing.Revision == request.Revision
            && briefing.GrantRevision == await ReadGrantAsync(db, alias, ct) ? briefing : null;
    }

    internal static IEnumerable<BriefingMessage> Selected(InboxBriefing briefing, BriefingCleanupScope scope) =>
        briefing.Messages.Where(m => m.CanMove && (m.Section == BriefingSection.Fyi && scope is BriefingCleanupScope.All or BriefingCleanupScope.Fyi
            || m.Section == BriefingSection.Junk && scope is BriefingCleanupScope.All or BriefingCleanupScope.Junk));

    internal static async Task<bool> IsCurrentPreviewAsync(TayOsDbContext db, ProtectedCache? cache, Job preview, CancellationToken ct) =>
        cache is not null && preview.ConnectionAlias is { } alias
        && JsonSerializer.Deserialize<DashboardJobPayload>(preview.Payload)?.BriefingCleanup is { } request
        && await ReadCurrentAsync(db, cache, alias, request, ct) is not null;

    internal static async Task<bool> IsCurrentPlanAsync(TayOsDbContext db, ProtectedCache? cache, Guid planId, CancellationToken ct)
    {
        var preview = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == planId, ct);
        return preview?.Kind == JobKind.PrepareBriefingCleanup && await IsCurrentPreviewAsync(db, cache, preview, ct);
    }

    private static IOrderedQueryable<Job> Latest(TayOsDbContext db, string alias) =>
        CompletedBriefings(db).Where(j => j.ConnectionAlias == alias).OrderByDescending(j => j.Sequence);

    private static IQueryable<Job> CompletedBriefings(TayOsDbContext db) =>
        db.Jobs.Where(j => j.Kind == JobKind.DigestInboxBriefing && j.Status == WorkItemStatus.Completed);

    private static Task<Guid?> ReadGrantAsync(TayOsDbContext db, string alias, CancellationToken ct) =>
        db.ConnectedAccounts.Where(a => a.ConnectionId == alias && (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0)
            .Select(a => (Guid?)a.Revision).SingleOrDefaultAsync(ct);
}
