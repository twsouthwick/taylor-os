using TayOs.Images;
using TayOs.Models;

namespace TayOs.Photos;

/// <summary>A photo in a memory: the provider's opaque image key and an optional placeholder, never bytes or a URL.</summary>
public sealed record MemoryPhoto(string Key, string? Placeholder = null);

/// <summary>An "On this day" memory: photos taken on this date in <see cref="Year"/>.</summary>
public sealed record PhotoMemory(int Year, IReadOnlyList<MemoryPhoto> Photos);

/// <summary>
/// Reads an account's "On this day" memories. Providers return only photo keys, years and placeholders; they never return
/// people, places or other photo metadata.
/// </summary>
public interface IPhotoMemoriesFeature
{
    /// <summary>The memories the provider shows on <paramref name="date"/>, one or more per earlier year.</summary>
    /// <exception cref="Accounts.AccountProviderException">The provider failed or rejected the credential.</exception>
    Task<IReadOnlyList<PhotoMemory>> ReadOnThisDayAsync(DateOnly date, CancellationToken ct);

    /// <summary>
    /// The https link that opens the photo in the provider's own app, or null when there is no such link. It never contacts
    /// the provider.
    /// </summary>
    Uri? WebLink(string photoKey);
}

/// <summary>How the latest memories sync of an account went.</summary>
public enum PhotoMemoryStatus { Fresh, Unavailable, Reconnect, Throttled }

/// <summary>An owner's account with Photos read access.</summary>
public sealed record PhotoMemoryAccount(string Alias, Guid Revision);

/// <summary>
/// An account's saved memories for <see cref="SyncedFor"/>, replaced by each sync, and the date and time of its latest sync
/// attempt. A failed attempt keeps the last memories and records its <see cref="Status"/>; <see cref="SyncedFor"/> is null
/// until an attempt succeeds.
/// </summary>
public sealed record PhotoMemorySource(string Alias, DateOnly AttemptedFor, DateTimeOffset AttemptedAt, DateOnly? SyncedFor,
    DateTimeOffset? SyncedAt, PhotoMemoryStatus Status, IReadOnlyList<PhotoMemory> Memories);

/// <summary>The sync attempt whose job lease must still be held when its memories or status are saved.</summary>
public sealed record PhotoJobFence(Guid OwnerId, Guid JobId, Guid? LeaseToken);

/// <summary>
/// Whether a sync's write was saved. <see cref="SourceChanged"/> means the account lost Photos read access or was
/// reconnected; <see cref="LeaseLost"/> means a newer attempt owns the job.
/// </summary>
public enum PhotoRecordResult { Saved, SourceChanged, LeaseLost }

/// <summary>
/// The opened owner's saved memories. Every method is scoped to that owner and to accounts that still have Photos read
/// access with the revision the memories were synced under. It never contacts a provider.
/// </summary>
public interface IPhotoMemoryStore
{
    Task<IReadOnlyList<PhotoMemoryAccount>> ReadAccountsAsync(CancellationToken ct);

    /// <summary>Each readable account's saved memories, or none for an account that hasn't attempted a sync under its grant.</summary>
    Task<IReadOnlyList<PhotoMemorySource>> ReadSourcesAsync(CancellationToken ct);

    /// <summary>
    /// Replaces the account's memories with <paramref name="memories"/> for <paramref name="date"/>. Saves nothing when the
    /// account lost Photos read access, its grant changed from <paramref name="revision"/>, or the attempt no longer holds
    /// <paramref name="fence"/>.
    /// </summary>
    Task<PhotoRecordResult> RecordMemoriesAsync(string alias, Guid revision, PhotoJobFence fence, DateOnly date,
        DateTimeOffset syncedAt, IReadOnlyList<PhotoMemory> memories, CancellationToken ct);

    /// <summary>
    /// Records a failed sync attempt for <paramref name="date"/>, made at <paramref name="attemptedAt"/>, and its status,
    /// keeping memories saved under <paramref name="revision"/>. It's fenced like <see cref="RecordMemoriesAsync"/>.
    /// </summary>
    Task<PhotoRecordResult> MarkStatusAsync(string alias, Guid revision, PhotoJobFence fence, DateOnly date,
        DateTimeOffset attemptedAt, PhotoMemoryStatus status, CancellationToken ct);
}

public static class PhotoMemoryLimits
{
    /// <summary>The most earlier years kept per account, newest first.</summary>
    public const int MaxYears = 10;

    /// <summary>The most photos kept per year.</summary>
    public const int MaxPhotosPerYear = 4;

    public const int MinYear = 1000;
    public const int MaxYear = 9999;

    /// <summary>Whether <paramref name="photo"/> can be shown as an <see cref="ImageRef"/>.</summary>
    public static bool IsValid(MemoryPhoto photo) =>
        photo.Key is { Length: > 0 and <= ImageRef.MaxKeyLength } key && !key.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
        && (photo.Placeholder is null || IsPlaceholder(photo.Placeholder));

    /// <summary>Whether <paramref name="placeholder"/> is a base64 placeholder an <see cref="ImageRef"/> accepts.</summary>
    public static bool IsPlaceholder(string placeholder) =>
        placeholder.Length is > 0 and <= ImageRef.MaxPlaceholderLength
        && placeholder.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=' or '-' or '_');
}

public static class PhotosJobKinds
{
    public static JobKind SyncMemories { get; } = new("SyncPhotoMemories");
}

public static class PhotosChangeTopics
{
    public static ChangeTopic Memories(string? accountAlias = null) => new("photos.memories", accountAlias);
}
