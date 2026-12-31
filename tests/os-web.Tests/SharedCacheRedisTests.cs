using System.Text;
using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StackExchange.Redis;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

/// <summary>Checks the AppHost's Redis wiring against the real container started through Aspire.</summary>
[Trait("Category", "Integration")]
[Collection(AppHostCollection.Name)]
public sealed class SharedCacheRedisTests
{
    [Fact]
    public async Task TheAppHostCacheStoresPrefixedEncryptedEntries()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var cancellation = timeout.Token;
        var appHost = await TestAppHost.CreateBuilderAsync([], cancellation);
        var resourceNames = appHost.Resources.Select(resource => resource.Name).ToArray();
        await using var app = await appHost.BuildAsync(cancellation);
        await app.StartAsync(cancellation);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(SharedCacheRegistration.ConnectionName, cancellation);

        // Register the cache exactly as os-web does, with the connection string Aspire injects.
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Testing" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{SharedCacheRegistration.ConnectionName}"] =
                await app.GetConnectionStringAsync(SharedCacheRegistration.ConnectionName, cancellation)
        });
        builder.Services.AddDataProtection();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.AddSharedCache();
        // If Aspire enables TLS for the local container, CI has no trusted developer certificate. Test-only: the
        // container is loopback and disposable; os-web itself uses normal certificate validation.
        builder.Services.PostConfigureAll<ConfigurationOptions>(options => options.CertificateValidation += (_, _, _, _) => true);
        using var host = builder.Build();

        var owner = Guid.NewGuid();
        var scope = CacheScope.Connection(owner, "conn1", 0);
        var cache = host.Services.GetRequiredService<ISharedCache>();
        const string body = "synthetic body";
        var redis = host.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var key = "tayos:testing:" + SharedCacheKeys.Build(CacheFeature.MailBody, scope, "message-1");

        // Act
        // GetOrCreateAsync can return before HybridCache's L2 write; SetAsync awaits that write.
        await cache.SetAsync(CacheFeature.MailBody, scope, "message-1", body, ct: cancellation);
        var cached = await cache.TryGetAsync<string>(CacheFeature.MailBody, scope, "message-1", cancellation);
        var data = (byte[]?)await redis.HashGetAsync(key, "data");
        var ttl = await redis.KeyTimeToLiveAsync(key);

        // Assert
        Assert.Contains(SharedCacheRegistration.ConnectionName, resourceNames);
        Assert.DoesNotContain("pgweb", resourceNames);
        Assert.Equal(body, cached);
        Assert.DoesNotContain("message-1", key);
        Assert.NotNull(data);
        Assert.NotEmpty(data);
        Assert.DoesNotContain(body, Encoding.UTF8.GetString(data));
        Assert.NotNull(ttl);
        Assert.InRange(ttl.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(15));
    }
}
