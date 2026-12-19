using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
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
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Attempts = 1 };
        await using var first = CreateReplica(job.OwnerId, distributed);
        await using var second = CreateReplica(job.OwnerId, distributed, first.GetRequiredService<IDataProtectionProvider>());
        await using var other = CreateReplica(Guid.NewGuid(), distributed, first.GetRequiredService<IDataProtectionProvider>());
        second.GetRequiredService<IJobQueue>().GetAsync(job.Id, default).Returns(job);
        var store = first.GetRequiredService<JobLogStore>();
        var reader = second.GetRequiredService<JobLogStore>();
        var changes = first.GetRequiredService<IOwnerChanges>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var attempt = store.StartAttempt(job, timeout.Token);

        await LogAsync(() => attempt.LogInformation("Started."));
        Assert.Equal("Started.", Assert.Single(await reader.ReadAsync(job.Id.ToString(), default)).Message);

        await LogAsync(() => attempt.LogWarning(new InvalidOperationException("private diagnostic"), "HTTP {StatusCode}.", 503));
        var lines = await reader.ReadAsync(job.Id.ToString(), default);
        Assert.Equal(["Started.", "HTTP 503."], lines.Select(line => line.Message));
        Assert.Equal("Warning", lines[1].Level);
        Assert.Equal(TimeSpan.FromHours(1), Assert.Single(distributed.Entries).Value.Options.AbsoluteExpirationRelativeToNow);
        Assert.Empty(await other.GetRequiredService<JobLogStore>().ReadAsync(job.Id.ToString(), default));

        async Task LogAsync(Action log)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = changes.Watch(job.OwnerId, ChangeTopic.Jobs).RegisterChangeCallback(_ => changed.SetResult(), null);
            log();
            await changed.Task.WaitAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task RetainsOnlyTheLatestEntriesAndAttempts()
    {
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Attempts = 4 };
        await using var services = CreateReplica(job.OwnerId);
        var store = services.GetRequiredService<JobLogStore>();
        services.GetRequiredService<IJobQueue>().GetAsync(job.Id, default).Returns(job);
        for (var i = 1; i <= job.Attempts; i++)
        {
            await using var attempt = store.StartAttempt(job with { Attempts = i }, default);
            for (var line = 1; line <= 42; line++)
            {
                attempt.LogInformation("Entry {Line}", line);
            }
        }

        var lines = await store.ReadAsync(job.Id.ToString(), default);
        Assert.Equal(120, lines.Count);
        Assert.Equal([2, 3, 4], lines.Select(line => line.Attempt).Distinct());
        Assert.Equal(Enumerable.Range(3, 40).Select(i => $"Entry {i}"),
            lines.Where(line => line.Attempt == 4).Select(line => line.Message));
    }

    private static ServiceProvider CreateReplica(Guid owner, IDistributedCache? distributed = null, IDataProtectionProvider? protection = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(new FakeTimeProvider())
            .AddSingleton(protection ?? new EphemeralDataProtectionProvider())
            .AddSingleton(Substitute.For<IJobQueue>())
            .AddSingleton<ICurrentUser>(new TayOs.Tests.Infrastructure.TestCurrentUser(owner))
            .AddOwnerChanges()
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
