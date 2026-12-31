using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using TayOs.Data;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class AccountDataRetentionTests
{
    [Fact]
    public async Task A_failing_retention_does_not_stop_the_others_from_purging_after_a_disconnect()
    {
        // Arrange
        var host = Host.CreateEmptyApplicationBuilder(null);
        host.Services.AddLogging();
        host.TayOs.AddAccountDataRetention<FailingRetention>().AddAccountDataRetention<RecordingRetention>();
        await using var services = host.Services.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var user = Substitute.For<ITayOsUser>();
        var observer = Assert.Single(scope.ServiceProvider.GetServices<IAccountDisconnectObserver>());

        // Act
        await observer.OnDisconnectedAsync(user, "gone", default);

        // Assert
        Assert.Same(user, scope.ServiceProvider.GetServices<IAccountDataRetention>().OfType<RecordingRetention>().Single().Purged);
    }

    private sealed class FailingRetention : IAccountDataRetention
    {
        public IQueryable<Guid> Owners(TayOsDbContextBase db) => throw new NotSupportedException();

        public Task PurgeAsync(ITayOsUser user, DateTimeOffset now, CancellationToken ct) =>
            throw new InvalidOperationException("Server detail that must not be logged.");
    }

    private sealed class RecordingRetention : IAccountDataRetention
    {
        public ITayOsUser? Purged { get; private set; }

        public IQueryable<Guid> Owners(TayOsDbContextBase db) => throw new NotSupportedException();

        public Task PurgeAsync(ITayOsUser user, DateTimeOffset now, CancellationToken ct)
        {
            Purged = user;
            return Task.CompletedTask;
        }
    }
}
