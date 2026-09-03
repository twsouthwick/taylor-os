using System.Text.Json;

namespace TayOs.Services;

/// <summary>
/// Persists the (non-secret) mailbox selection to local app data so the user's explicit choice
/// of mailbox survives an app restart. No credentials live here - only the alias/provider the
/// user picked - since that selection itself must remain an explicit, user-driven choice rather
/// than something Graph auth implicitly restores.
/// </summary>
public sealed class MailboxSelectionStore
{
    private readonly string _filePath;

    public MailboxSelectionStore()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TayOs",
            "personal-mail");
        Directory.CreateDirectory(root);
        _filePath = Path.Combine(root, "selection.json");
    }

    public MailboxSelectionState Load()
    {
        if (!File.Exists(_filePath))
        {
            return new MailboxSelectionState();
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            var record = JsonSerializer.Deserialize<StoredSelection>(json);
            if (record is null)
            {
                return new MailboxSelectionState();
            }

            return new MailboxSelectionState
            {
                SelectedAlias = record.SelectedAlias,
                Provider = record.Provider ?? "personal",
                UpdatedAtUtc = record.UpdatedAtUtc ?? DateTimeOffset.UtcNow
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A corrupt or inaccessible selection file must never crash startup; fall back to
            // no selection so the user is required to explicitly choose again.
            return new MailboxSelectionState();
        }
    }

    public void Save(MailboxSelectionState state)
    {
        var record = new StoredSelection(state.SelectedAlias, state.Provider, state.UpdatedAtUtc);
        var json = JsonSerializer.Serialize(record);
        File.WriteAllText(_filePath, json);
    }

    private sealed record StoredSelection(string? SelectedAlias, string? Provider, DateTimeOffset? UpdatedAtUtc);
}
