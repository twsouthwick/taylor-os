using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using TayOs.Accounts;
using TayOs.Images;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AccountImageCacheTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Revision = Guid.NewGuid();
    private static readonly ImageRef Image = new("asset-1");

    [Fact]
    public async Task AnImageIsServedWithoutMetadataAndFetchedOnce()
    {
        // Arrange
        using var cache = Cache(new FakeTimeProvider());
        var opens = 0;
        await GetAsync(cache, Revision, () => { opens++; return Content(Jpeg("Exif\0\0GPS")); });

        // Act
        var result = await GetAsync(cache, Revision, () => { opens++; return Content(Jpeg("Exif\0\0GPS")); });

        // Assert
        Assert.Equal(AccountImageOutcome.Found, result.Outcome);
        Assert.Equal("image/jpeg", result.Image!.ContentType);
        Assert.DoesNotContain("GPS", Encoding.Latin1.GetString(result.Image.Bytes));
        Assert.Equal(1, opens);
    }

    [Fact]
    public async Task AReconnectFetchesTheImageAgain()
    {
        // Arrange
        using var cache = Cache(new FakeTimeProvider());
        var opens = 0;
        await GetAsync(cache, Revision, () => { opens++; return Content(Jpeg()); });

        // Act
        await GetAsync(cache, Guid.NewGuid(), () => { opens++; return Content(Jpeg()); });

        // Assert
        Assert.Equal(2, opens);
    }

    [Theory]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>", "image/svg+xml")]
    [InlineData("<svg/>", "image/jpeg")]
    [InlineData("<html></html>", "text/html")]
    [InlineData("BM\0\0\0\0", "image/bmp")]
    public async Task ContentThatIsNotASupportedRasterImageIsNotFoundAndNotRetriedForAMinute(string body, string declared)
    {
        // Arrange
        var clock = new FakeTimeProvider();
        using var cache = Cache(clock);
        var opens = 0;
        await GetAsync(cache, Revision, () => { opens++; return Content(Encoding.UTF8.GetBytes(body), declared); });

        // Act
        var result = await GetAsync(cache, Revision, () => { opens++; return Content(Jpeg()); });
        clock.Advance(AccountImageCache.FailureLifetime);
        var retried = await GetAsync(cache, Revision, () => { opens++; return Content(Jpeg()); });

        // Assert
        Assert.Equal(AccountImageOutcome.NotFound, result.Outcome);
        Assert.Equal(AccountImageOutcome.Found, retried.Outcome);
        Assert.Equal(2, opens);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnImageOverTheSizeLimitIsNotFound(bool declared)
    {
        // Arrange
        using var cache = Cache(new FakeTimeProvider());
        var image = Jpeg(padding: AccountImageCache.MaxImageBytes);
        var content = new AccountImageContent(new MemoryStream(image), "image/jpeg") { DeclaredLength = declared ? image.Length : null };

        // Act
        var result = await GetAsync(cache, Revision, () => Task.FromResult<AccountImageContent?>(content));

        // Assert
        Assert.Equal(AccountImageOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public async Task AnOwnerOverItsBudgetStillGetsImagesThatAreNotCached()
    {
        // Arrange
        using var cache = Cache(new FakeTimeProvider());
        var image = Jpeg(padding: 4 * 1024 * 1024);
        var count = (int)(AccountImageCache.MaxOwnerBytes / image.Length) + 2;
        for (var i = 0; i < count - 1; i++)
            await cache.GetAsync(Owner, "photos", Revision, new($"asset-{i}"), _ => Content(image), default);

        // Act
        var result = await cache.GetAsync(Owner, "photos", Revision, new("last"), _ => Content(image), default);

        // Assert
        Assert.Equal(AccountImageOutcome.Found, result.Outcome);
        Assert.InRange(cache.OwnerBytes(Owner), 1, AccountImageCache.MaxOwnerBytes);
        Assert.Equal(0, cache.OwnerBytes(Guid.NewGuid()));
    }

    [Fact]
    public async Task FetchesBeyondTheAccountLimitAreBusyAtTheDeadline()
    {
        // Arrange
        var clock = new FakeTimeProvider();
        using var cache = Cache(clock);
        var release = new TaskCompletionSource();
        var started = 0;
        async Task<AccountImageContent?> Hold(CancellationToken ct)
        {
            Interlocked.Increment(ref started);
            await release.Task.WaitAsync(ct);
            return await Content(Jpeg());
        }
        var held = Enumerable.Range(0, AccountImageCache.MaxConcurrentPerAccount)
            .Select(i => cache.GetAsync(Owner, "photos", Revision, new($"held-{i}"), Hold, default)).ToArray();
        var queued = cache.GetAsync(Owner, "photos", Revision, new("queued"), Hold, default);
        var free = await cache.GetAsync(Owner, "other", Revision, new("free"), _ => Content(Jpeg()), default);
        // The queued fetch may get a released slot while the deadline cancels, so count before it.
        var startedBeforeDeadline = Volatile.Read(ref started);

        // Act
        clock.Advance(AccountImageCache.Timeout);
        var result = await queued;

        // Assert
        Assert.Equal(AccountImageOutcome.Found, free.Outcome);
        Assert.Equal(AccountImageOutcome.Busy, result.Outcome);
        Assert.Equal(AccountImageCache.MaxConcurrentPerAccount, startedBeforeDeadline);
        release.SetResult();
        await Task.WhenAll(held);
    }

    [Fact]
    public async Task AQueuedRequestForAnImageThatJustFailedDoesNotFetchAgain()
    {
        // Arrange
        using var cache = Cache(new FakeTimeProvider());
        var failing = new TaskCompletionSource();
        var others = new TaskCompletionSource();
        var opens = 0;
        Func<CancellationToken, Task<AccountImageContent?>> Missing(TaskCompletionSource release) => async ct =>
        {
            Interlocked.Increment(ref opens);
            await release.Task.WaitAsync(ct);
            return null;
        };
        var first = cache.GetAsync(Owner, "photos", Revision, Image, Missing(failing), default);
        var held = Enumerable.Range(1, AccountImageCache.MaxConcurrentPerAccount - 1)
            .Select(i => cache.GetAsync(Owner, "photos", Revision, new($"held-{i}"), Missing(others), default)).ToArray();
        var queued = cache.GetAsync(Owner, "photos", Revision, Image, Missing(others), default);

        // Act
        failing.SetResult();
        await first;
        var result = await queued;

        // Assert
        others.SetResult();
        await Task.WhenAll(held);
        Assert.Equal(AccountImageOutcome.NotFound, result.Outcome);
        Assert.Equal(AccountImageCache.MaxConcurrentPerAccount, opens);
    }

    [Theory]
    [InlineData(AccountProviderFailure.Throttled, true)]
    [InlineData(AccountProviderFailure.Transient, true)]
    [InlineData(AccountProviderFailure.ReconnectRequired, false)]
    public async Task ProviderFailuresAreBusyOnlyWhenTheyMayClear(AccountProviderFailure failure, bool busy)
    {
        // Arrange
        using var cache = Cache(new FakeTimeProvider());

        // Act
        var result = await GetAsync(cache, Revision, () => throw new AccountProviderException(failure));

        // Assert
        Assert.Equal(busy ? AccountImageOutcome.Busy : AccountImageOutcome.NotFound, result.Outcome);
    }

    private static AccountImageCache Cache(TimeProvider clock) => new(clock, NullLogger<AccountImageCache>.Instance);

    private static Task<AccountImageResult> GetAsync(AccountImageCache cache, Guid revision, Func<Task<AccountImageContent?>> open) =>
        cache.GetAsync(Owner, "photos", revision, Image, _ => open(), default);

    private static Task<AccountImageContent?> Content(byte[] bytes, string? declared = "image/jpeg") =>
        Task.FromResult<AccountImageContent?>(new AccountImageContent(new MemoryStream(bytes), declared));

    internal static byte[] Jpeg(string? app1 = null, int padding = 0)
    {
        var segments = new List<byte>([0xFF, 0xD8]);
        if (app1 is not null)
        {
            var payload = Encoding.Latin1.GetBytes(app1);
            segments.AddRange([0xFF, 0xE1, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2)]);
            segments.AddRange(payload);
        }
        segments.AddRange([0xFF, 0xC0, 0x00, 0x03, 0x08, 0xFF, 0xDA, 0x00, 0x03, 0x01, 0x12, 0x34]);
        segments.AddRange(new byte[padding]);
        segments.AddRange([0xFF, 0xD9]);
        return [.. segments];
    }
}
