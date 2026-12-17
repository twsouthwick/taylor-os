using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace TayOs.Data;

internal static class ProtectedCacheUpgrade
{
    // The migration marks every pre-existing value, even if a provider's original text starts with this prefix.
    private const string LegacyPrefix = "legacy:";
    private const int BatchSize = 256;

    public static async Task SealAsync(TayOsDbContext db, IDataProtectionProvider? protection, CancellationToken ct)
    {
        var messages = db.InboxMessages.IgnoreQueryFilters().Where(m =>
            (m.Preview != null && m.Preview.StartsWith(LegacyPrefix))
            || (m.ClassificationRationale != null && m.ClassificationRationale.StartsWith(LegacyPrefix)));
        var states = db.InboxSyncStates.IgnoreQueryFilters().Where(s => s.Cursor != null && s.Cursor.StartsWith(LegacyPrefix));
        // Job results were JSON objects. The new representation is a JSON string containing ciphertext.
        var jobs = db.Jobs.FromSqlRaw("""SELECT * FROM jobs WHERE jsonb_typeof("Result") = 'object'""").IgnoreQueryFilters();
        if (!await messages.AnyAsync(ct) && !await states.AnyAsync(ct) && !await jobs.AnyAsync(ct))
        {
            return;
        }

        if (protection is null)
        {
            throw new InvalidOperationException("Set DataProtection:CertificatePath before upgrading saved dashboard payloads.");
        }

        var cache = new ProtectedCache(protection);
        // Run under the schema bootstrap lock before workers or web requests can see any unsealed rows.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        while (await messages.AsNoTracking().Take(BatchSize).ToListAsync(ct) is { Count: > 0 } batch)
        {
            foreach (var row in batch)
            {
                var preview = Seal(row.Preview, () => cache.ForMailbox(row.OwnerId, row.MailboxAlias, "preview", row.ProviderMessageId));
                var rationale = Seal(row.ClassificationRationale, () => cache.ForMailbox(row.OwnerId, row.MailboxAlias, "rationale", row.ProviderMessageId));
                await messages.Where(m => m.OwnerId == row.OwnerId && m.MailboxAlias == row.MailboxAlias && m.ProviderMessageId == row.ProviderMessageId)
                    .ExecuteUpdateAsync(set => set.SetProperty(m => m.Preview, preview)
                        .SetProperty(m => m.ClassificationRationale, rationale), ct);
            }
        }
        while (await states.AsNoTracking().Take(BatchSize).ToListAsync(ct) is { Count: > 0 } batch)
        {
            foreach (var row in batch)
            {
                var cursor = Seal(row.Cursor, () => cache.ForMailbox(row.OwnerId, row.MailboxAlias, "cursor"));
                await states.Where(s => s.OwnerId == row.OwnerId && s.MailboxAlias == row.MailboxAlias)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.Cursor, cursor), ct);
            }
        }
        while (await jobs.AsNoTracking().Take(BatchSize).ToListAsync(ct) is { Count: > 0 } batch)
        {
            foreach (var row in batch)
            {
                var result = cache.SealJobResult(row.OwnerId, row.ExecutionId, row.Result!);
                await db.Jobs.IgnoreQueryFilters().Where(j => j.OwnerId == row.OwnerId && j.Id == row.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(j => j.Result, result), ct);
            }
        }
        await transaction.CommitAsync(ct);
    }

    private static string? Seal(string? value, Func<IDataProtector> protector) =>
        value?.StartsWith(LegacyPrefix, StringComparison.Ordinal) == true
            ? protector().Protect(value[LegacyPrefix.Length..])
            : value;
}
