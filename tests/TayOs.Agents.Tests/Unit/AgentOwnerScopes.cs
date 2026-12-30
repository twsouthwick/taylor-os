using TayOs.Testing.Fakes;

namespace TayOs.Tests.Unit;

/// <summary>
/// Opens owners for the Agents scheduler. Each owner a test opened through <see cref="AgentUnitHost.OpenAsync"/> opens
/// again with the same <see cref="AgentJobs"/> queue; any other owner fails as a removed one. A system scope reads the
/// host's root services, where the in-memory stores are registered.
/// </summary>
internal sealed class AgentOwnerScopes(AgentUnitHost test) : IOwnerScopeFactory
{
    private TayOsTestHost? _host;

    public Dictionary<Guid, AgentJobs> Jobs { get; } = [];

    public TayOsTestHost Host
    {
        get => _host ?? throw new InvalidOperationException("Build the test host first.");
        set => _host = value;
    }

    public ValueTask<AsyncServiceScope> CreateSystemScopeAsync() => ValueTask.FromResult(Host.Services.CreateAsyncScope());

    public async ValueTask<IOpenTayOsUser> OpenUserAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (!Jobs.ContainsKey(ownerId))
        {
            throw new OwnerMissingException();
        }
        return (await test.OpenAsync(Host, ownerId: ownerId)).User;
    }
}
