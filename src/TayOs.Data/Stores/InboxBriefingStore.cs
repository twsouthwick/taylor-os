using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

internal sealed record BriefingInput(string Id, int ContentVersion, string Sender, string Subject, string Preview,
    BriefingSection Section, bool CanCleanUp);

internal sealed record BriefingSnapshot(Guid GrantRevision, IReadOnlyList<BriefingInput> Messages, InboxBriefing? Previous = null);

internal interface IInboxBriefingSource
{
    Task<BriefingSnapshot?> ReadInputsAsync(Guid owner, string alias, int limit, CancellationToken ct);
}

internal sealed class InboxBriefingStore(OwnerScopedDbContextFactory contexts, ProtectedCache cache) : IInboxBriefingSource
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
        var eligible = CleanupPlanStore.Eligible(db, alias, null);
        var rows = await db.InboxMessages.AsNoTracking().Where(m => m.MailboxAlias == alias && m.HandledAtUtc == null)
            .OrderByDescending(m => m.Attention != null && m.Attention != MailCategory.None)
            .ThenByDescending(m => m.ReceivedAtUtc).ThenBy(m => m.ProviderMessageId).Take(limit)
            .Select(m => new
            {
                m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject, m.Preview, m.Attention, m.Suggestion,
                Eligible = eligible.Any(e => e.ProviderMessageId == m.ProviderMessageId)
            }).ToListAsync(ct);
        var job = await Latest(db, alias).AsNoTracking().FirstOrDefaultAsync(ct);
        var previous = job is not null && cache.TryReadJobResult(job.ToSnapshot(), out var result)
            && result?.InboxBriefing is { } saved && saved.GrantRevision == grant ? saved : null;
        await transaction.CommitAsync(ct);
        return new(grant.Value, rows.Select(m => new BriefingInput(m.ProviderMessageId, m.ContentVersion, m.Sender, m.Subject,
            InboxStore.ReadPreview(cache, owner, alias, m.ProviderMessageId, m.Preview),
            m.Attention is not (null or MailCategory.None) ? BriefingSection.NeedsYou
                : m.Eligible && m.Suggestion == MailSuggestion.Delete ? BriefingSection.Junk : BriefingSection.Fyi,
            m.Eligible && m.Suggestion is MailSuggestion.Archive or MailSuggestion.Delete)).ToArray(), previous);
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
        var ids = result.Messages.Select(m => m.Id).ToArray();
        var current = await db.InboxMessages.AsNoTracking().Where(m => m.MailboxAlias == alias && m.HandledAtUtc == null
            && ids.Contains(m.ProviderMessageId))
            .Select(m => new { m.ProviderMessageId, m.ContentVersion }).ToDictionaryAsync(m => m.ProviderMessageId, m => m.ContentVersion, ct);
        await transaction.CommitAsync(ct);
        return result with { Messages = result.Messages.Where(m => current.TryGetValue(m.Id, out var version)
            && version == m.ContentVersion).ToArray() };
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
            || current.Revision != revision || current.GrantRevision != await ReadGrantAsync(db, alias, ct)
            || update(current) is not { } changed)
        {
            return false;
        }
        job.Result = cache.SealJobResult(owner, job.ExecutionId,
            JsonSerializer.Serialize(result with { InboxBriefing = changed with { Revision = Guid.NewGuid() } }));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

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
