using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using TayOs.Data;
using TayOs.Images;
using TayOs.Models;

namespace TayOs.Services;

internal enum AccountImageOutcome { Found, NotFound, Busy }

internal sealed record CachedAccountImage(byte[] Bytes, string ContentType)
{
    /// <summary>The entity tag of these exact bytes, so a regenerated image never revalidates as the old one.</summary>
    public string Tag { get; } = $"\"{Base64Url.EncodeToString(SHA256.HashData(Bytes))}\"";
}

internal sealed record AccountImageResult(AccountImageOutcome Outcome, CachedAccountImage? Image = null)
{
    public static AccountImageResult NotFound { get; } = new(AccountImageOutcome.NotFound);
    public static AccountImageResult Busy { get; } = new(AccountImageOutcome.Busy);
}

/// <summary>
/// Validated, metadata-free account images in a bounded memory cache on this replica. Private bytes never go to the
/// shared cache. Entries are keyed by owner, alias, grant revision and image, so a reconnect never serves an old entry;
/// each owner has a byte budget, and fetches are bounded per account and overall.
/// </summary>
internal sealed partial class AccountImageCache : IDisposable
{
    internal const int MaxImageBytes = 5 * 1024 * 1024;
    internal const long MaxCacheBytes = 128 * 1024 * 1024;
    internal const long MaxOwnerBytes = 24 * 1024 * 1024;
    internal const int MaxConcurrentPerAccount = 2;
    internal const int MaxConcurrent = 8;
    internal const int MaxWaiting = 64;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);
    internal static readonly TimeSpan FailureLifetime = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly TimeProvider _clock;
    private readonly ILogger<AccountImageCache> _logger;
    private readonly MemoryCache _images;
    private readonly MemoryCache _failures;
    private readonly SemaphoreSlim _fetches = new(MaxConcurrent);
    private readonly Dictionary<(Guid Owner, string Alias), AccountGate> _accounts = [];
    private readonly Dictionary<Guid, long> _ownerBytes = [];
    private int _waiting;

    public AccountImageCache(TimeProvider clock, ILogger<AccountImageCache> logger)
    {
        (_clock, _logger) = (clock, logger);
        _images = new(new MemoryCacheOptions { SizeLimit = MaxCacheBytes, Clock = new CacheClock(clock) });
        _failures = new(new MemoryCacheOptions { SizeLimit = 4096, Clock = new CacheClock(clock) });
    }

    private sealed record EntryKey(Guid Owner, string Alias, Guid Revision, ImageVariant Variant, string Key);

    private sealed class AccountGate
    {
        public SemaphoreSlim Semaphore { get; } = new(MaxConcurrentPerAccount);
        public int Users { get; set; }
    }

    /// <summary>
    /// The image, from the cache or by calling <paramref name="open"/>. The bytes must sniff as a supported raster format,
    /// strip cleanly and stay within <see cref="MaxImageBytes"/>.
    /// </summary>
    public async Task<AccountImageResult> GetAsync(Guid owner, string alias, Guid revision, ImageRef image,
        Func<CancellationToken, Task<AccountImageContent?>> open, CancellationToken ct)
    {
        var entry = new EntryKey(owner, alias, revision, image.Variant, image.Key);
        if (_images.TryGetValue(entry, out CachedAccountImage? cached) && cached is not null)
            return new(AccountImageOutcome.Found, cached);
        if (_failures.TryGetValue(entry, out _))
            return AccountImageResult.NotFound;

        if (Interlocked.Increment(ref _waiting) > MaxWaiting)
        {
            Interlocked.Decrement(ref _waiting);
            return AccountImageResult.Busy;
        }

        var gate = Enter(owner, alias);
        // The deadline includes time spent queued behind other fetches.
        using var timeout = new CancellationTokenSource(Timeout, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var token = linked.Token;
        var heldAccount = false;
        var heldFetch = false;
        try
        {
            await gate.Semaphore.WaitAsync(token);
            heldAccount = true;
            await _fetches.WaitAsync(token);
            heldFetch = true;

            // Another request for the same image may have filled it, or failed it, while this one queued.
            if (_images.TryGetValue(entry, out cached) && cached is not null)
                return new(AccountImageOutcome.Found, cached);
            if (_failures.TryGetValue(entry, out _))
                return AccountImageResult.NotFound;

            await using var content = await open(token);
            if (content is null)
                return Fail(entry, "missing");

            var bytes = await ReadAsync(content, token);
            if (bytes is null)
                return Fail(entry, "too-large");
            if (Clean(bytes) is not { } clean)
                return Fail(entry, "unsupported");

            Store(entry, clean);
            return new(AccountImageOutcome.Found, clean);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LogBusy(_logger);
            return AccountImageResult.Busy;
        }
        catch (AccountProviderException ex) when (ex.Failure is AccountProviderFailure.Throttled or AccountProviderFailure.Transient)
        {
            LogBusy(_logger);
            return AccountImageResult.Busy;
        }
        catch (Exception ex) when (ex is AccountProviderException or HttpRequestException or IOException or InvalidDataException)
        {
            return Fail(entry, ex.GetType().Name);
        }
        finally
        {
            if (heldFetch)
                _fetches.Release();
            if (heldAccount)
                gate.Semaphore.Release();
            Leave(owner, alias, gate);
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>
    /// The image without its metadata, when <paramref name="bytes"/> sniff as a supported raster format, strip cleanly and
    /// still sniff as the same format. SVG and every other format are rejected.
    /// </summary>
    internal static CachedAccountImage? Clean(byte[] bytes)
    {
        if (ImageSignature.Sniff(bytes) is not { } contentType || ImageMetadata.Strip(bytes, contentType) is not { } stripped
            || ImageSignature.Sniff(stripped) != contentType)
            return null;
        return new(stripped, contentType);
    }

    /// <summary>The content's bytes, or null as soon as it's known to exceed <see cref="MaxImageBytes"/>.</summary>
    internal static async Task<byte[]?> ReadAsync(AccountImageContent content, CancellationToken ct)
    {
        if (content.DeclaredLength > MaxImageBytes)
            return null;

        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await content.Content.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxImageBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private void Store(EntryKey entry, CachedAccountImage image)
    {
        var size = image.Bytes.Length;
        lock (_ownerBytes)
        {
            // An owner over budget still gets the image; it just isn't cached.
            var used = _ownerBytes.GetValueOrDefault(entry.Owner);
            if (used + size > MaxOwnerBytes)
            {
                LogOwnerBudget(_logger);
                return;
            }
            _ownerBytes[entry.Owner] = used + size;
        }

        var options = new MemoryCacheEntryOptions { Size = size, AbsoluteExpirationRelativeToNow = Lifetime };
        options.RegisterPostEvictionCallback((_, _, _, _) => Release(entry.Owner, size));
        _images.Set(entry, image, options);
    }

    private void Release(Guid owner, long size)
    {
        lock (_ownerBytes)
        {
            var remaining = _ownerBytes.GetValueOrDefault(owner) - size;
            if (remaining > 0)
                _ownerBytes[owner] = remaining;
            else
                _ownerBytes.Remove(owner);
        }
    }

    /// <summary>The bytes this owner's cached images use, for tests.</summary>
    internal long OwnerBytes(Guid owner)
    {
        lock (_ownerBytes)
            return _ownerBytes.GetValueOrDefault(owner);
    }

    private AccountImageResult Fail(EntryKey entry, string reason)
    {
        LogFailure(_logger, reason);
        _failures.Set(entry, true, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = FailureLifetime });
        return AccountImageResult.NotFound;
    }

    private AccountGate Enter(Guid owner, string alias)
    {
        lock (_accounts)
        {
            if (!_accounts.TryGetValue((owner, alias), out var gate))
                _accounts[(owner, alias)] = gate = new();
            gate.Users++;
            return gate;
        }
    }

    private void Leave(Guid owner, string alias, AccountGate gate)
    {
        lock (_accounts)
        {
            if (--gate.Users == 0)
            {
                _accounts.Remove((owner, alias));
                gate.Semaphore.Dispose();
            }
        }
    }

    public void Dispose()
    {
        _images.Dispose();
        _failures.Dispose();
        _fetches.Dispose();
    }

    private sealed class CacheClock(TimeProvider clock) : ISystemClock
    {
        public DateTimeOffset UtcNow => clock.GetUtcNow();
    }

    [LoggerMessage(EventId = 9912, Level = LogLevel.Information, Message = "An account image couldn't be served ({Reason}).")]
    private static partial void LogFailure(ILogger logger, string reason);

    [LoggerMessage(EventId = 9913, Level = LogLevel.Warning, Message = "Account image fetches are saturated or timed out.")]
    private static partial void LogBusy(ILogger logger);

    [LoggerMessage(EventId = 9914, Level = LogLevel.Information, Message = "An owner's account image cache budget is full.")]
    private static partial void LogOwnerBudget(ILogger logger);
}

/// <summary>The signed-in owner's handle links. Each alias's grant revision is reused until its account changes.</summary>
internal sealed class AccountImageLinks(ITayOsUser user, AccountImageHandles handles) : IAccountImageLinks
{
    private readonly ConcurrentDictionary<string, (Task<Guid?> Revision, IChangeToken Changed)> _revisions = new(StringComparer.Ordinal);

    public async ValueTask<string?> GetUrlAsync(AccountImageReference image, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (await RevisionAsync(image.AccountAlias, ct) is not { } revision)
            return null;
        return await handles.CreateAsync(user.Id, image.AccountAlias, revision, image.Image, ct) is { } handle
            ? $"{IAccountImageLinks.RoutePrefix}/{handle}"
            : null;
    }

    private Task<Guid?> RevisionAsync(string alias, CancellationToken ct)
    {
        if (_revisions.TryGetValue(alias, out var known) && !known.Changed.HasChanged && !known.Revision.IsFaulted
            && !known.Revision.IsCanceled)
            return known.Revision;

        var changed = user.Changes.Watch(ChangeTopic.Account(alias));
        var revision = user.ReadAccountRevisionAsync<IAccountImageFeature>(alias, ct);
        _revisions[alias] = (revision, changed);
        return revision;
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            if (context.Services.GetService<AccountImageHandles>() is { } handles)
                context.Host.Features.Set<IAccountImageLinks>(new AccountImageLinks(context.Host, handles));
            return next();
        }
    }
}

internal static class AccountImageEndpoints
{
    internal const string CacheControl = "private, max-age=86400";
    internal const string ContentSecurityPolicy = "default-src 'none'; sandbox";

    extension(ITayOsBuilder tayOs)
    {
        /// <summary>Registers private account images: the handle key ring, the image cache and the owner's links.</summary>
        public ITayOsBuilder AddAccountImages()
        {
            var services = tayOs.Builder.Services;
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IImageHandleKeyStore, ImageHandleKeyStore>();
            services.TryAddSingleton<ImageHandleKeyRing>();
            services.TryAddSingleton<AccountImageHandles>();
            services.TryAddSingleton<AccountImageCache>();
            return tayOs.AddFeatureProvider<IUserFeatureContext, AccountImageLinks.Link>();
        }
    }

    /// <summary>
    /// Maps <c>/images/{handle}</c>. Only the signed-in owner whose grant the handle was signed for can read it; every
    /// other handle gets the same 404.
    /// </summary>
    internal static void MapAccountImages(this IEndpointRouteBuilder endpoints)
    {
        if (!endpoints.ServiceProvider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(AccountImageCache)))
            return;

        endpoints.MapGet($"{IAccountImageLinks.RoutePrefix}/{{handle}}", async (string handle, HttpContext context,
            AccountImageHandles handles, AccountImageCache images) =>
        {
            var ct = context.RequestAborted;
            var user = context.GetTayOsUser();
            if (!AccountImageHandles.TryRead(handle, out var parsed)
                || await user.ReadAccountRevisionAsync<IAccountImageFeature>(parsed.Alias, ct) is not { } revision
                || !await handles.VerifyAsync(user.Id, revision, parsed, ct))
                return NotFound(context);

            var result = await images.GetAsync(user.Id, parsed.Alias, revision, parsed.Image,
                token => OpenAsync(user, parsed, revision, token), ct);
            switch (result)
            {
                case { Outcome: AccountImageOutcome.Found, Image: { } image }:
                    var headers = context.Response.Headers;
                    headers.CacheControl = CacheControl;
                    headers.XContentTypeOptions = "nosniff";
                    headers.ContentSecurityPolicy = ContentSecurityPolicy;
                    headers["Cross-Origin-Resource-Policy"] = "same-origin";
                    headers["Referrer-Policy"] = "no-referrer";
                    // Private caching is per browser, so a cached response must not outlive the sign-in it was served to.
                    headers.Vary = "Cookie";
                    return Results.Bytes(image.Bytes, image.ContentType, entityTag: new EntityTagHeaderValue(image.Tag));
                case { Outcome: AccountImageOutcome.Busy }:
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Headers.RetryAfter = "5";
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                default:
                    return NotFound(context);
            }
        }).RequireAuthorization(OwnerIdentity.Policy).WithMetadata(new SkipStatusCodePagesAttribute());
    }

    // Reads the image within the account's lifetime, so the provider's client outlives the stream.
    private static async Task<AccountImageContent?> OpenAsync(ITayOsUser user, ParsedImageHandle handle, Guid revision,
        CancellationToken ct)
    {
        var (account, _) = await user.BindAccountAsync(handle.Alias, revision, ct);
        if (account is null)
            return null;
        try
        {
            if (account.Features.Get<IAccountImageFeature>() is not { } feature
                || await feature.OpenAsync(handle.Image, ct) is not { } content)
                return null;
            await using (content)
            {
                var bytes = await AccountImageCache.ReadAsync(content, ct)
                    ?? throw new InvalidDataException("The image exceeds the size limit.");
                return new AccountImageContent(new MemoryStream(bytes, writable: false), content.DeclaredType)
                {
                    DeclaredLength = bytes.Length
                };
            }
        }
        finally
        {
            await FeatureHostLifetime.ReleaseAsync(account);
        }
    }

    private static IResult NotFound(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.NotFound();
    }
}
