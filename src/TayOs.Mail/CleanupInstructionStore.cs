
namespace TayOs.Mail;

/// <summary>
/// The owner's saved plain-language cleanup instructions, per user or per mailbox. Agentic cleanup turns read the ones that
/// apply to their mailbox. Every read and write is scoped to the owner.
/// </summary>
internal sealed class CleanupInstructionStore(IUserDbContextFactory contexts, TimeProvider time) : ICleanupInstructions
{
    /// <summary>The owner's instructions for every mailbox, then those for <paramref name="alias"/>, oldest first.</summary>
    public async Task<IReadOnlyList<CleanupInstructionView>> ListAsync(string alias, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        var instructions = await db.CleanupInstructions.AsNoTracking()
            .Where(i => i.MailboxAlias == null || i.MailboxAlias == alias)
            .OrderBy(i => i.MailboxAlias != null).ThenBy(i => i.CreatedAtUtc).ThenBy(i => i.Id).ToListAsync(ct);
        return instructions.Select(i => new CleanupInstructionView(i.Id, i.MailboxAlias, i.Name, i.Text, i.CreatedAtUtc)).ToList();
    }

    /// <summary>
    /// Saves an instruction for every mailbox, or for one of the owner's own mailboxes. Text is trimmed and cleaned of
    /// control characters; empty or over-long text, or more than <see cref="CleanupInstruction.MaxPerScope"/> in a scope,
    /// is rejected.
    /// </summary>
    public async Task<(CleanupInstructionSaveResult Result, CleanupInstructionView? Instruction)> SaveAsync(string? alias,
        string name, string text, CancellationToken ct)
    {
        var cleanName = InboxText.Clean(name, CleanupInstruction.MaxNameLength + 1);
        var cleanText = InboxText.Clean(text, CleanupInstruction.MaxTextLength + 1);
        if (cleanName.Length is 0 or > CleanupInstruction.MaxNameLength || cleanText.Length is 0 or > CleanupInstruction.MaxTextLength)
        {
            return (CleanupInstructionSaveResult.Invalid, null);
        }

        // The owner lock makes the mailbox check and the per-scope limit hold until the insert commits.
        await using var locked = await OwnerLockedDb.OpenAsync(contexts, ct);
        var ownerId = locked.Db.RequiredOwnerId;
        var db = locked.Db;
        if (alias is not null && !await db.AccountConnections.AnyAsync(a => a.Alias == alias, ct))
        {
            return (CleanupInstructionSaveResult.MailboxNotFound, null);
        }
        if (await db.CleanupInstructions.CountAsync(i => i.MailboxAlias == alias, ct) >= CleanupInstruction.MaxPerScope)
        {
            return (CleanupInstructionSaveResult.LimitReached, null);
        }

        var instruction = new CleanupInstruction
        {
            OwnerId = ownerId, Id = Guid.NewGuid(), MailboxAlias = alias, Name = cleanName, Text = cleanText, CreatedAtUtc = time.GetUtcNow()
        };
        db.CleanupInstructions.Add(instruction);
        await db.SaveChangesAsync(ct);
        await locked.CommitAsync(ct);
        return (CleanupInstructionSaveResult.Saved,
            new CleanupInstructionView(instruction.Id, alias, instruction.Name, instruction.Text, instruction.CreatedAtUtc));
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        await using var db = await contexts.CreateDbContextAsync(ct);
        return await db.CleanupInstructions.Where(i => i.Id == id).ExecuteDeleteAsync(ct) == 1;
    }
}

internal static class CleanupInstructionRegistration
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddCleanupInstructions()
        {
            builder.Builder.Services.TryAddScoped<CleanupInstructionStore>();
            builder.Builder.Services.TryAddScoped<ICleanupInstructions>(provider => provider.GetRequiredService<CleanupInstructionStore>());
            return builder;
        }
    }
}
