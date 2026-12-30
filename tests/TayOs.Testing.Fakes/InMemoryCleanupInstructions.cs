using TayOs.Mail;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's saved cleanup instructions, for testing how cleanup jobs use them. The real store's text cleaning, mailbox
/// check and per-scope limit aren't modelled; empty text is rejected.
/// </summary>
public sealed class InMemoryCleanupInstructions(TimeProvider time) : ICleanupInstructions
{
    private readonly List<CleanupInstructionView> _instructions = [];
    private readonly Lock _gate = new();

    public Task<IReadOnlyList<CleanupInstructionView>> ListAsync(string alias, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<CleanupInstructionView>>(_instructions
                .Where(i => i.MailboxAlias is null || i.MailboxAlias == alias).OrderBy(i => i.MailboxAlias is not null).ToList());
    }

    public Task<(CleanupInstructionSaveResult Result, CleanupInstructionView? Instruction)> SaveAsync(string? alias, string name,
        string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(text))
            return Task.FromResult<(CleanupInstructionSaveResult, CleanupInstructionView?)>((CleanupInstructionSaveResult.Invalid, null));
        var instruction = new CleanupInstructionView(Guid.NewGuid(), alias, name.Trim(), text.Trim(), time.GetUtcNow());
        lock (_gate)
            _instructions.Add(instruction);
        return Task.FromResult<(CleanupInstructionSaveResult, CleanupInstructionView?)>((CleanupInstructionSaveResult.Saved, instruction));
    }

    public Task<bool> DeleteAsync(Guid id, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_instructions.RemoveAll(i => i.Id == id) == 1);
    }
}
