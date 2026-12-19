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
        return await InboxStore.ReadMailboxesAsync(db, ct, requireMail: true);
    }

    public async Task<BriefingSnapshot?> ReadInputsAsync(Guid owner, string alias, int limit, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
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

        var eligible = CleanupPlanStore.Eligible(db, alias, null);
        var rows = await db.InboxMessages.AsNoTracking().Where(m => m.MailboxAlias == alias && m.HandledAtUtc == null)
            .OrderByDescending(m => m.Attention != null && m.Attention != MailCategory.None && m.Attention != MailCategory.NotForMe)
            .ThenByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId).Take(limit)
            .Select(m => new
            {
                m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject, m.Preview, m.Attention, m.Suggestion,
                Eligible = eligible.Any(e => e.ProviderMessageId == m.ProviderMessageId)
            }).ToListAsync(ct);
        await transaction.CommitAsync(ct);
        return new(grant.Value, rows.Select(m => new BriefingInput(m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject,
            InboxStore.ReadPreview(cache, owner, alias, m.ProviderMessageId, m.Preview),
            InboxMessageView.NeedsAttention(m.Attention) ? BriefingSection.NeedsYou
                : m.Eligible && m.Suggestion == MailSuggestion.Delete ? BriefingSection.Junk : BriefingSection.Fyi,
            m.Eligible && m.Suggestion is MailSuggestion.Archive or MailSuggestion.Delete)).ToArray(), corrections);
    }

    public async Task<InboxBriefing?> ReadAsync(Guid owner, string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(owner, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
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
        await transaction.CommitAsync(ct);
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
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await OwnerScopedDbContextFactory.LockOwnerAsync(db, owner, ct);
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
        foreach (var (before, after) in visible.Messages.Zip(changed.Messages).Where(pair => pair.First != pair.Second))
        {
            var raw = messages[after.Id];
            messages[after.Id] = raw with
            {
                Section = before.Section != after.Section ? after.Section : raw.Section,
                Keep = before.Keep != after.Keep ? after.Keep : raw.Keep,
                Why = before.Why != after.Why ? after.Why : raw.Why,
                Actions = before.Actions != after.Actions ? after.Actions : raw.Actions
            };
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
            var keep = messages[after.Id].Keep;
            if (section is null && !keep && done.Count == 0)
            {
                corrections.Remove(after.Id);
            }
            else
            {
                corrections[after.Id] = new(after.ContentVersion, section, keep, done.ToArray());
            }
        }
        job.Result = cache.SealJobResult(owner, job.ExecutionId,
            JsonSerializer.Serialize(result with { InboxBriefing = current with
            {
                Messages = current.Messages.Select(m => messages[m.Id]).ToArray(),
                Revision = Guid.NewGuid(), Corrections = corrections
            } }));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static IQueryable<InboxMessageRecord> CurrentMessages(TayOsDbContext db, string alias, InboxBriefing briefing)
    {
        var ids = briefing.Messages.Select(m => m.Id).ToArray();
        return db.InboxMessages.Where(m => m.MailboxAlias == alias && m.HandledAtUtc == null && ids.Contains(m.ProviderMessageId));
    }

    private static BriefingMessage WithSavedAttention(BriefingMessage message, MailCategory? attention) =>
        attention == MailCategory.NotForMe
            ? message with { Section = BriefingSection.Fyi, Keep = true, CanCleanUp = false, Why = "You marked this as not for you." }
            : InboxMessageView.NeedsAttention(attention)
                ? message with
                {
                    Section = BriefingSection.NeedsYou,
                    Why = message.Section == BriefingSection.NeedsYou ? message.Why : "Marked as needing you in the saved Inbox."
                }
                : message.Section is BriefingSection.NeedsYou or BriefingSection.Handled
                    ? message with { Section = BriefingSection.Fyi, Keep = true, CanCleanUp = false, Why = "" }
                    : message;

    internal static async Task<InboxBriefing?> ReadCurrentAsync(TayOsDbContext db, ProtectedCache cache, string alias,
        BriefingCleanupRequest request, CancellationToken ct)
    {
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
        db.Jobs.Where(j => j.Kind == JobKind.DigestInboxBriefing && j.ConnectionAlias == alias
            && j.Status == WorkItemStatus.Completed).OrderByDescending(j => j.Sequence);

    private static Task<Guid?> ReadGrantAsync(TayOsDbContext db, string alias, CancellationToken ct) =>
        db.ConnectedAccounts.Where(a => a.ConnectionId == alias && (a.Capabilities & ConnectedAccountCapabilities.Mail) != 0)
            .Select(a => (Guid?)a.Revision).SingleOrDefaultAsync(ct);
}
