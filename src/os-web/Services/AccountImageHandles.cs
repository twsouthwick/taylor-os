using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using TayOs.Data;
using TayOs.Images;

namespace TayOs.Services;

/// <summary>
/// The shared ring of keys that sign private image handles. Each key signs for one <see cref="RotationPeriod"/> and is still
/// accepted for <see cref="Overlap"/> after that, longer than browsers may cache a handle. Keys are random, saved once per
/// period with Data Protection at rest, and pruned when they retire. Each replica keeps the keys it read, so forcing a
/// rotation means deleting the rows and then restarting every replica.
/// </summary>
internal sealed partial class ImageHandleKeyRing(IImageHandleKeyStore store, IDataProtectionProvider protection, TimeProvider clock,
    ILogger<ImageHandleKeyRing> logger)
{
    internal const string Purpose = "TaylorOS.ImageHandles.Keys.v1";
    internal static readonly TimeSpan RotationPeriod = TimeSpan.FromDays(30);
    internal static readonly TimeSpan Overlap = TimeSpan.FromDays(2);
    internal const int KeyBytes = 32;

    private readonly IDataProtector _protector = protection.CreateProtector(Purpose);
    private readonly ConcurrentDictionary<int, byte[]> _keys = new();
    // A retired or never-created key isn't looked up again for a minute, so forged handles can't make every request read.
    private readonly ConcurrentDictionary<int, DateTimeOffset> _missing = new();
    internal static readonly TimeSpan MissingKeyRetry = TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _load = new(1, 1);

    internal static int PeriodOf(DateTimeOffset time) =>
        checked((int)(time.ToUnixTimeSeconds() / (long)RotationPeriod.TotalSeconds));

    private static DateTimeOffset StartOf(int period) =>
        DateTimeOffset.FromUnixTimeSeconds(period * (long)RotationPeriod.TotalSeconds);

    /// <summary>The current period's key, created on first use, or null when the saved key can't be read.</summary>
    public async ValueTask<(int Id, byte[] Key)?> GetSigningKeyAsync(CancellationToken ct)
    {
        var id = PeriodOf(clock.GetUtcNow());
        return await GetAsync(id, create: true, ct) is { } key ? (id, key) : null;
    }

    /// <summary>The key with <paramref name="id"/> if it still verifies handles, or null once it retired.</summary>
    public async ValueTask<byte[]?> GetVerificationKeyAsync(int id, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var current = PeriodOf(now);
        if (id == current)
            return await GetAsync(id, create: true, ct);
        return id == current - 1 && now < StartOf(current) + Overlap ? await GetAsync(id, create: false, ct) : null;
    }

    private async ValueTask<byte[]?> GetAsync(int id, bool create, CancellationToken ct)
    {
        if (_keys.TryGetValue(id, out var key))
            return key;
        if (!create && _missing.TryGetValue(id, out var missedAt) && clock.GetUtcNow() - missedAt < MissingKeyRetry)
            return null;

        await _load.WaitAsync(ct);
        try
        {
            if (_keys.TryGetValue(id, out key))
                return key;
            await LoadAsync(id - 1, ct);
            if (_keys.TryGetValue(id, out key))
                return key;
            if (!create)
            {
                _missing[id] = clock.GetUtcNow();
                return null;
            }

            var secret = RandomNumberGenerator.GetBytes(KeyBytes);
            var record = new ImageHandleKeyRecord { Id = id, CreatedAtUtc = clock.GetUtcNow(), ProtectedKey = _protector.Protect(secret) };
            if (await store.TryAddAsync(record, ct))
            {
                _keys[id] = secret;
                await store.PruneAsync(id - 1, ct);
                return secret;
            }

            // Another replica saved this period's key first.
            await LoadAsync(id, ct);
            return _keys.GetValueOrDefault(id);
        }
        finally
        {
            _load.Release();
        }
    }

    private async Task LoadAsync(int minimumId, CancellationToken ct)
    {
        foreach (var id in _keys.Keys.Where(id => id < minimumId))
            _keys.TryRemove(id, out _);
        foreach (var id in _missing.Keys.Where(id => id < minimumId))
            _missing.TryRemove(id, out _);

        foreach (var record in await store.ReadAsync(minimumId, ct))
        {
            try
            {
                _keys[record.Id] = _protector.Unprotect(record.ProtectedKey);
            }
            catch (CryptographicException)
            {
                LogUnreadableKey(logger, record.Id);
            }
        }
    }

    [LoggerMessage(EventId = 9911, Level = LogLevel.Warning,
        Message = "Image handle key {KeyId} couldn't be unprotected; handles it signed won't verify.")]
    private static partial void LogUnreadableKey(ILogger logger, int keyId);
}

/// <summary>A handle's fields, before its MAC is checked.</summary>
internal sealed record ParsedImageHandle(int KeyId, string Alias, ImageRef Image, byte[] Mac)
{
    /// <summary>The MAC as it appears in the handle, for the response's entity tag.</summary>
    public string Tag => Base64Url.EncodeToString(Mac);
}

/// <summary>
/// Creates and checks private image handles: <c>v1.{keyId}.{t|p}.{alias}.{key}.{mac}</c>, with the alias and key in
/// base64url. The MAC is HMAC-SHA256 over the owner, alias, grant revision, key ID, variant and key, so another owner's
/// handle, a reconnect, a removed account or a retired key all fail the same check. Owner and revision aren't in the
/// handle; the endpoint supplies them from the request and the owner's current grant.
/// </summary>
internal sealed class AccountImageHandles(ImageHandleKeyRing keys)
{
    internal const int MaxLength = 512;
    private const string Version = "v1";
    private const int MacBytes = 32;
    private static readonly byte[] Label = "TaylorOS.ImageHandle.v1"u8.ToArray();

    /// <summary>A handle for <paramref name="image"/>, or null when it would be too long or no key can sign it.</summary>
    public async ValueTask<string?> CreateAsync(Guid owner, string alias, Guid revision, ImageRef image, CancellationToken ct)
    {
        if (await keys.GetSigningKeyAsync(ct) is not var (id, key))
            return null;
        var handle = string.Join('.', Version, id.ToString(CultureInfo.InvariantCulture), image.Variant == ImageVariant.Preview ? "p" : "t",
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes(alias)), Base64Url.EncodeToString(Encoding.UTF8.GetBytes(image.Key)),
            Base64Url.EncodeToString(Mac(key, owner, alias, revision, id, image)));
        return handle.Length <= MaxLength ? handle : null;
    }

    /// <summary>Whether <paramref name="handle"/>'s MAC matches this owner and revision under a key that still verifies.</summary>
    public async ValueTask<bool> VerifyAsync(Guid owner, Guid revision, ParsedImageHandle handle, CancellationToken ct) =>
        await keys.GetVerificationKeyAsync(handle.KeyId, ct) is { } key
        && CryptographicOperations.FixedTimeEquals(Mac(key, owner, handle.Alias, revision, handle.KeyId, handle.Image), handle.Mac);

    /// <summary>Reads a handle's fields without trusting them. Anything malformed returns false.</summary>
    public static bool TryRead(string? handle, out ParsedImageHandle parsed)
    {
        parsed = default!;
        if (handle is null || handle.Length > MaxLength)
            return false;

        var parts = handle.Split('.');
        if (parts is not [Version, var id, var variant, var alias, var key, var mac]
            || id.Length is 0 or > 9 || !id.All(char.IsAsciiDigit)
            || !int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var keyId)
            || variant is not ("t" or "p")
            || Decode(alias) is not { } aliasText || Decode(key) is not { } keyText
            || !TryDecode(mac, out var macBytes) || macBytes.Length != MacBytes
            || aliasText.Length is 0 or > AccountImageReference.MaxAliasLength || aliasText.Any(char.IsControl))
            return false;

        try
        {
            parsed = new(keyId, aliasText, new ImageRef(keyText, variant == "p" ? ImageVariant.Preview : ImageVariant.Thumbnail), macBytes);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string? Decode(string value)
    {
        if (!TryDecode(value, out var bytes))
            return null;
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool TryDecode(string value, out byte[] bytes)
    {
        bytes = [];
        if (value.Length is 0 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return false;
        var buffer = new byte[Base64Url.GetMaxDecodedLength(value.Length)];
        // The status-returning decoder, because the Try form throws on non-canonical trailing bits.
        if (Base64Url.DecodeFromChars(value, buffer, out var consumed, out var written) != OperationStatus.Done
            || consumed != value.Length)
            return false;
        bytes = buffer[..written];
        // Only the canonical encoding is accepted, so one image has one handle per key.
        return Base64Url.EncodeToString(bytes) == value;
    }

    private static byte[] Mac(byte[] key, Guid owner, string alias, Guid revision, int keyId, ImageRef image)
    {
        using var data = new MemoryStream();
        Write(data, Label);
        Write(data, owner.ToByteArray());
        Write(data, Encoding.UTF8.GetBytes(alias));
        Write(data, revision.ToByteArray());
        Span<byte> id = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(id, keyId);
        Write(data, id);
        Write(data, [(byte)image.Variant]);
        Write(data, Encoding.UTF8.GetBytes(image.Key));
        return HMACSHA256.HashData(key, data.ToArray());
    }

    // Length-prefixed, so no two different field sets serialize to the same bytes.
    private static void Write(Stream data, ReadOnlySpan<byte> field)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, field.Length);
        data.Write(length);
        data.Write(field);
    }
}
