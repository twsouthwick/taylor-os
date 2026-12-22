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
    public void SavedJobResultCanBeRestoredOnlyByTheSameOwnerAndExecution()
    {
        var cache = new ProtectedJobData(new EphemeralDataProtectionProvider());
        var owner = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var result = new JobResult([new("synthetic", "Summary", "Synthetic job output")], [], 1, 0);
        var ciphertext = cache.SealResult(owner, execution, JsonSerializer.Serialize(result));

        Assert.DoesNotContain("Synthetic job output", ciphertext);
        var restored = Assert.IsType<JobResult>(cache.ReadResult(new JobSnapshot { OwnerId = owner, ExecutionId = execution, Result = ciphertext }));
        Assert.Equal("Synthetic job output", Assert.Single(restored.Summaries).Value);
        Assert.False(cache.TryReadResult(new JobSnapshot { OwnerId = Guid.NewGuid(), ExecutionId = execution, Result = ciphertext }, out _));
        Assert.ThrowsAny<CryptographicException>(() =>
            cache.ReadResult(new JobSnapshot { OwnerId = owner, ExecutionId = Guid.NewGuid(), Result = ciphertext }));
    }
}
