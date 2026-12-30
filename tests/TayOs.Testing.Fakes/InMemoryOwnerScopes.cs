using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>
/// Opens owners for system work, such as a scheduler, without a database. Each added owner gets its own
/// <see cref="InMemoryJobQueue"/>, which its <c>user.Jobs</c> queues to. Opening an owner that wasn't added fails with
/// <see cref="OwnerMissingException"/>, as it does for a removed owner.
/// </summary>
public sealed class InMemoryOwnerScopes(TimeProvider time) : IOwnerScopeFactory
{
    private readonly ConcurrentDictionary<Guid, (InMemoryJobQueue Queue, Action<IFeatureCollection>? Seed)> _owners = new();

    /// <summary>Adds an owner and returns its job queue.</summary>
    public InMemoryJobQueue Add(Guid ownerId) => _owners.GetOrAdd(ownerId, _ => (new InMemoryJobQueue(time), null)).Queue;

    /// <summary>
    /// Adds an owner and returns its job queue. <paramref name="seed"/> installs the owner's features, such as its connected
    /// accounts, each time the owner is opened.
    /// </summary>
    public InMemoryJobQueue Add(Guid ownerId, Action<IFeatureCollection> seed) =>
        _owners.AddOrUpdate(ownerId, _ => (new InMemoryJobQueue(time), seed), (_, owner) => (owner.Queue, seed)).Queue;

    /// <summary>System scopes aren't modeled; register fakes for the system services the work reads instead.</summary>
    public ValueTask<AsyncServiceScope> CreateSystemScopeAsync() =>
        throw new NotSupportedException("Register fakes for the system services the work reads instead.");

    public ValueTask<IOpenTayOsUser> OpenUserAsync(Guid ownerId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!_owners.TryGetValue(ownerId, out var owner))
            throw new OwnerMissingException();
        var features = new FeatureCollection();
        features.Set<IJobQueue>(owner.Queue);
        features.Set<IAgentOrchestratorService>(new Jobs(owner.Queue));
        owner.Seed?.Invoke(features);
        return ValueTask.FromResult<IOpenTayOsUser>(new User(ownerId, features));
    }

    private sealed class User(Guid id, IFeatureCollection features) : IOpenTayOsUser
    {
        public Guid Id => id;
        public IFeatureCollection Features => features;
        public IChangeToken ChangeToken { get; } = new CancellationChangeToken(CancellationToken.None);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Jobs(InMemoryJobQueue queue) : IAgentOrchestratorService
    {
        public Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default) =>
            queue.EnqueueAsync(request, replaySafe: false, cancellationToken);

        public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WorkItemProgress>>([.. queue.Jobs.Select(job => job.Progress)]);

        public Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(queue.Jobs.Select(job => job.Progress).FirstOrDefault(progress => progress.Id == workItemId));

        public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default) =>
            Task.FromResult(queue.Cancel(workItemId));

        public Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The in-memory queue doesn't model retries.");
    }
}
