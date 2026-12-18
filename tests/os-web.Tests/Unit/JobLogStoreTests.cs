using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class JobLogStoreTests
{
    [Fact]
    public async Task SharesLiveEntriesAcrossReplicasButOnlyForTheJobOwner()
    {
        var distributed = new InMemoryDistributedCache();
        await using var first = CreateReplica(distributed);
        await using var second = CreateReplica(distributed, first.GetRequiredService<IDataProtectionProvider>());
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Attempts = 1 };
        second.GetRequiredService<IJobQueue>().GetAsync(job.OwnerId, job.Id, default).Returns(job);
        var store = first.GetRequiredService<JobLogStore>();
        var reader = second.GetRequiredService<JobLogStore>();
        using var watch = first.GetRequiredService<JobSignals>().Subscribe(job.OwnerId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var attempt = store.StartAttempt(job, timeout.Token);

        attempt.LogInformation("Started.");
        await watch.Signal.WaitAsync(Timeout.InfiniteTimeSpan, TimeProvider.System, timeout.Token);
        Assert.Equal("Started.", Assert.Single(await reader.ReadAsync(job.OwnerId, job.Id.ToString(), default)).Message);

        attempt.LogWarning(new InvalidOperationException("private diagnostic"), "HTTP {StatusCode}.", 503);
        await watch.Signal.WaitAsync(Timeout.InfiniteTimeSpan, TimeProvider.System, timeout.Token);
        var lines = await reader.ReadAsync(job.OwnerId, job.Id.ToString(), default);
        Assert.Equal(["Started.", "HTTP 503."], lines.Select(line => line.Message));
        Assert.Equal("Warning", lines[1].Level);
        Assert.Equal(TimeSpan.FromHours(1), Assert.Single(distributed.Entries).Value.Options.AbsoluteExpirationRelativeToNow);
        Assert.Empty(await reader.ReadAsync(Guid.NewGuid(), job.Id.ToString(), default));
    }

    [Fact]
    public async Task RetainsOnlyTheLatestEntriesAndAttempts()
    {
        await using var services = CreateReplica();
        var store = services.GetRequiredService<JobLogStore>();
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Attempts = 4 };
        services.GetRequiredService<IJobQueue>().GetAsync(job.OwnerId, job.Id, default).Returns(job);
        for (var i = 1; i <= job.Attempts; i++)
        {
            await using var attempt = store.StartAttempt(job with { Attempts = i }, default);
            for (var line = 1; line <= 42; line++)
            {
                attempt.LogInformation("Entry {Line}", line);
            }
        }

        var lines = await store.ReadAsync(job.OwnerId, job.Id.ToString(), default);
        Assert.Equal(120, lines.Count);
        Assert.Equal([2, 3, 4], lines.Select(line => line.Attempt).Distinct());
        Assert.Equal(Enumerable.Range(3, 40).Select(i => $"Entry {i}"),
            lines.Where(line => line.Attempt == 4).Select(line => line.Message));
    }

    private static ServiceProvider CreateReplica(IDistributedCache? distributed = null, IDataProtectionProvider? protection = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(new FakeTimeProvider())
            .AddSingleton(protection ?? new EphemeralDataProtectionProvider())
            .AddSingleton(Substitute.For<IJobQueue>())
            .AddSingleton<JobSignals>()
            .AddSingleton<ISharedCache, SharedCache>()
            .AddSingleton<JobLogStore>();
        if (distributed is not null)
        {
            services.AddSingleton(distributed);
        }
        services.AddHybridCache();
        return services.BuildServiceProvider();
    }
}
