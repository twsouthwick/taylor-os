using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class ProtectedCacheTests
{
    [Fact]
    public void DataProtectionRequiresCertificateOutsideDevelopment()
    {
        var configuration = new ConfigurationBuilder().Build();
        var exception = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddPostgresDataProtection(configuration, isDevelopment: false));
        Assert.Contains("DataProtection:CertificatePath", exception.Message);
    }

    [Fact]
    public void DevelopmentWithoutCertificateUsesTheDefaultKeyRing()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddPostgresDataProtection(new ConfigurationBuilder().Build(), isDevelopment: true);
        using var provider = services.BuildServiceProvider();
        // Resolving the provider does not read or write the per-user key ring.
        Assert.IsNotType<EphemeralDataProtectionProvider>(provider.GetRequiredService<IDataProtectionProvider>());
        Assert.Null(provider.GetService<IXmlRepository>());
    }

    [Fact]
    public void SavedJobResultCanBeRestoredOnlyByTheSameOwnerAndExecution()
    {
        var cache = new ProtectedCache(new EphemeralDataProtectionProvider());
        var owner = Guid.NewGuid();
        var execution = Guid.NewGuid();
        var result = new JobResult([new("synthetic", "Summary", "Synthetic job output")], [], 1, 0);
        var ciphertext = cache.SealJobResult(owner, execution, JsonSerializer.Serialize(result));

        Assert.DoesNotContain("Synthetic job output", ciphertext);
        var restored = Assert.IsType<JobResult>(cache.ReadJobResult(new JobSnapshot { OwnerId = owner, ExecutionId = execution, Result = ciphertext }));
        Assert.Equal("Synthetic job output", Assert.Single(restored.Summaries).Value);
        Assert.False(cache.TryReadJobResult(new JobSnapshot { OwnerId = Guid.NewGuid(), ExecutionId = execution, Result = ciphertext }, out _));
        Assert.ThrowsAny<CryptographicException>(() =>
            cache.ReadJobResult(new JobSnapshot { OwnerId = owner, ExecutionId = Guid.NewGuid(), Result = ciphertext }));
    }
}
