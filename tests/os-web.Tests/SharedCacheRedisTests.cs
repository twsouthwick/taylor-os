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

/// <summary>Checks the AppHost's Redis wiring against the real container. Runs on Linux CI with Docker only.</summary>
[Trait("Category", "Integration")]
[Trait("Requires", "Docker")]
[Collection(AppHostCollection.Name)]
public sealed class SharedCacheRedisTests
{
    [LinuxFact]
    public async Task TheAppHostCacheStoresPrefixedEncryptedEntries()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var cancellation = timeout.Token;
        var appHost = await DistributedApplicationTestingBuilder.CreateAsync<Projects.TayOs_AppHost>(cancellation);
        Assert.Contains(appHost.Resources, resource => resource.Name == SharedCacheRegistration.ConnectionName);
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
        Assert.True(builder.AddTayOsSharedCache());
        // If Aspire enables TLS for the local container, CI has no trusted developer certificate. Test-only: the
        // container is loopback and disposable; os-web itself uses normal certificate validation.
        builder.Services.PostConfigureAll<ConfigurationOptions>(options => options.CertificateValidation += (_, _, _, _) => true);
        using var host = builder.Build();

        var owner = Guid.NewGuid();
        var scope = CacheScope.Connection(owner, "conn1", 0);
        var cache = host.Services.GetRequiredService<ISharedCache>();
        Assert.Equal("synthetic body", await cache.GetOrCreateAsync(CacheFeature.MailBody, scope, "message-1",
            _ => ValueTask.FromResult("synthetic body"), ct: cancellation));

        var redis = host.Services.GetRequiredService<IConnectionMultiplexer>();
        var server = redis.GetServers().Single();
        var keys = server.Keys(pattern: "*").Select(k => k.ToString()).ToArray();
        var key = Assert.Single(keys, k => k.Contains(owner.ToString("N")));
        Assert.StartsWith("tayos:testing:v1:mail-body:connection:", key);
        Assert.DoesNotContain("message-1", key);
        var ttl = await redis.GetDatabase().KeyTimeToLiveAsync(key);
        Assert.InRange(ttl!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(15));
    }
}
