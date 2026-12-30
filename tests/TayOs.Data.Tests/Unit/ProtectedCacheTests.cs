using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using TayOs.Data;
using TayOs.Jobs;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class ProtectedCacheTests
{
    [Fact]
    public void SealingAJobResultHidesThePlainText()
    {
        // Arrange
        using var cache = new ProtectedJobData(new EphemeralDataProtectionProvider());
        var owner = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var json = JobResultJson();

        // Act
        var ciphertext = cache.SealResult(owner, execution, json);

        // Assert
        Assert.DoesNotContain("Synthetic job output", ciphertext);
    }

    [Fact]
    public void TheOriginalOwnerAndExecutionCanRestoreAJobResult()
    {
        // Arrange
        using var cache = new ProtectedJobData(new EphemeralDataProtectionProvider());
        var job = SealJobResult(cache);

        // Act
        var restored = cache.ReadResult(job);

        // Assert
        Assert.Equal("Synthetic job output", Assert.Single(Assert.IsType<JobResult>(restored).Summaries).Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AJobResultCannotBeReadWithADifferentOwnerOrExecution(bool changeOwner)
    {
        // Arrange
        using var cache = new ProtectedJobData(new EphemeralDataProtectionProvider());
        var job = SealJobResult(cache);
        job = changeOwner ? job with { OwnerId = Guid.NewGuid() } : job with { ExecutionId = Guid.NewGuid() };

        // Act
        var restored = cache.TryReadResult(job, out var result);

        // Assert
        Assert.False(restored);
        Assert.Null(result);
    }

    [Fact]
    public void ReadingAJobResultForADifferentExecutionThrows()
    {
        // Arrange
        using var cache = new ProtectedJobData(new EphemeralDataProtectionProvider());
        var job = SealJobResult(cache) with { ExecutionId = Guid.NewGuid() };

        // Act & Assert
        Assert.ThrowsAny<CryptographicException>(() => cache.ReadResult(job));
    }

    private static JobSnapshot SealJobResult(ProtectedJobData cache)
    {
        var owner = Guid.NewGuid();
        var execution = Guid.NewGuid();
        return new JobSnapshot { OwnerId = owner, ExecutionId = execution, Result = cache.SealResult(owner, execution, JobResultJson()) };
    }

    private static string JobResultJson() =>
        JsonSerializer.Serialize(new JobResult([new("synthetic", "Summary", "Synthetic job output")], [], 1, 0));
}
