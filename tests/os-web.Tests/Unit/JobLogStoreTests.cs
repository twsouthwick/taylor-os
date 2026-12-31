using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using IJobQueue = TayOs.Jobs.IJobQueue;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class JobLogStoreTests
{
    [Fact]
    public async Task SharesLiveEntriesAcrossReplicasButOnlyWithTheJobOwnersReader()
    {
        // Arrange
        var distributed = new InMemoryDistributedCache();
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Attempts = 1 };
        await using var first = CreateReplica(distributed);
        await using var second = CreateReplica(distributed, first.GetRequiredService<IDataProtectionProvider>());
        var ownersQueue = Substitute.For<IJobQueue>();
        ownersQueue.GetAsync(job.Id, default).Returns(job);
        var reader = new JobLogReader(ownersQueue, second.GetRequiredService<JobLogStore>());
        var changes = first.GetRequiredService<OwnerChanges>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var attempt = first.GetRequiredService<JobLogStore>().StartAttempt(job, timeout.Token);
        await LogAsync(changes, job, () => attempt.LogInformation("Started."), timeout.Token);
        // An earlier read must not leave the other replica with a stale copy of the log.
        await reader.ReadAsync(job.Id.ToString(), default);
        await LogAsync(changes, job, () => attempt.LogWarning(new InvalidOperationException("private diagnostic"), "HTTP {StatusCode}.", 503),
            timeout.Token);

        // Act
        var lines = await reader.ReadAsync(job.Id.ToString(), default);

        // Assert
        Assert.Equal(["Started.", "HTTP 503."], lines.Select(line => line.Message));
        Assert.Equal(["Information", "Warning"], lines.Select(line => line.Level));
        Assert.Equal(TimeSpan.FromHours(1), Assert.Single(distributed.Entries).Value.Options.AbsoluteExpirationRelativeToNow);
    }

    [Fact]
    public async Task TheOwnersReaderSeesTheFirstEntryBeforeAnotherIsLogged()
    {
        // Arrange
        var distributed = new InMemoryDistributedCache();
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Attempts = 1 };
        await using var first = CreateReplica(distributed);
        await using var second = CreateReplica(distributed, first.GetRequiredService<IDataProtectionProvider>());
        var ownersQueue = Substitute.For<IJobQueue>();
        ownersQueue.GetAsync(job.Id, default).Returns(job);
        var reader = new JobLogReader(ownersQueue, second.GetRequiredService<JobLogStore>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var attempt = first.GetRequiredService<JobLogStore>().StartAttempt(job, timeout.Token);
        await LogAsync(first.GetRequiredService<OwnerChanges>(), job, () => attempt.LogInformation("Started."), timeout.Token);

        // Act
        var lines = await reader.ReadAsync(job.Id.ToString(), default);

        // Assert
        Assert.Equal("Started.", Assert.Single(lines).Message);
    }

    [Fact]
    public async Task AReaderForAnotherOwnerSeesNoLiveEntries()
    {
        // Arrange
        var distributed = new InMemoryDistributedCache();
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Attempts = 1 };
        await using var first = CreateReplica(distributed);
        await using var second = CreateReplica(distributed, first.GetRequiredService<IDataProtectionProvider>());
        var otherReader = new JobLogReader(Substitute.For<IJobQueue>(), second.GetRequiredService<JobLogStore>());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var attempt = first.GetRequiredService<JobLogStore>().StartAttempt(job, timeout.Token);
        await LogAsync(first.GetRequiredService<OwnerChanges>(), job, () => attempt.LogInformation("Started."), timeout.Token);

        // Act
        var lines = await otherReader.ReadAsync(job.Id.ToString(), default);

        // Assert
        Assert.Empty(lines);
    }

    [Fact]
    public async Task RetainsOnlyTheLatestEntriesAndAttempts()
    {
        // Arrange
        var job = new JobSnapshot { Id = Guid.NewGuid(), OwnerId = Guid.NewGuid(), Attempts = 4 };
        await using var services = CreateReplica();
        var store = services.GetRequiredService<JobLogStore>();
        var queue = Substitute.For<IJobQueue>();
        queue.GetAsync(job.Id, default).Returns(job);
        var reader = new JobLogReader(queue, store);
        for (var i = 1; i <= job.Attempts; i++)
        {
            await using var attempt = store.StartAttempt(job with { Attempts = i }, default);
            for (var line = 1; line <= 42; line++)
            {
                attempt.LogInformation("Entry {Line}", line);
            }
        }

        // Act
        var lines = await reader.ReadAsync(job.Id.ToString(), default);

        // Assert
        Assert.Equal(120, lines.Count);
        Assert.Equal([2, 3, 4], lines.Select(line => line.Attempt).Distinct());
        Assert.Equal(Enumerable.Range(3, 40).Select(i => $"Entry {i}"),
            lines.Where(line => line.Attempt == 4).Select(line => line.Message));
    }

    private static async Task LogAsync(OwnerChanges changes, JobSnapshot job, Action log, CancellationToken ct)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = changes.Watch(job.OwnerId, ChangeTopic.Jobs).RegisterChangeCallback(_ => changed.TrySetResult(), null);
        log();
        await changed.Task.WaitAsync(ct);
    }

    private static ServiceProvider CreateReplica(IDistributedCache? distributed = null, IDataProtectionProvider? protection = null)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(new FakeTimeProvider())
            .AddSingleton(protection ?? new EphemeralDataProtectionProvider())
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
